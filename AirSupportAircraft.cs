using System;
using System.Collections.Generic;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 单架空中支援飞机的运行逻辑（纯运动学飞行，不依赖原生 Aircraft AI）：
    ///   Ingress（从地图外飞向打击点）→ OnStation（搜索/攻击）→ Egress（接近垂直爬升离场）→ 删除。
    /// 对潜：飞越目标头顶，在 TorpedoDropRadiusUnits 内投反潜鱼雷（whichNavy=0，原生通用声自导）。
    /// 对舰：进入 LaunchRangeYards 内按间隔齐射反舰导弹（完全照搬玩家机 DropWeapon 的初始化字段）。
    /// </summary>
    internal class AirSupportAircraft : MonoBehaviour
    {
        private enum Phase
        {
            Ingress = 0,
            OnStation = 1,
            Egress = 2,
            Wreck = 3,  // 被击落：残骸冒烟翻滚坠落，落水后回收
            Done = 4
        }

        private const float CruiseY = 1006f;

        // 在场支援机登记表（GO → 飞机逻辑），供敌防空导弹制导补丁判断「目标是不是支援机」并取速度
        private static readonly Dictionary<GameObject, AirSupportAircraft> Instances = new Dictionary<GameObject, AirSupportAircraft>();

        private SupportMission mission;
        private int aircraftID;
        private int weaponID;
        private int ammo;
        private Vector3 strikePoint;
        private DatabaseAircraftData data;
        private DatabaseWeaponData weapon;
        private float airspeed;
        private float turnRate;
        private float lifeTimer;
        private float stationTimer;
        private float actionTimer;
        private Phase phase;
        private Vessel target;
        private MapContact icon;
        private Vessel playerVessel;
        private EpicModPlayerAircraft proxy;
        private float durability;
        private float radarRangeYards; // 出击机型在 aircraft.txt/sensors.txt 里配置的雷达距离（码），0 = 该机型无雷达
        private float weaponRangeYards; // 机载武器最大射程（weapons.txt 的 WeaponRanges 上限，码），0 = 未知/不限制
        private float seekerRangeYards; // 机载导弹索敌距离（weapons.txt 的 SensorRange，码），0 = 未知
        private float attackRangeYards; // 对舰开火距离（码）：LaunchRangeYards>0 用它，否则 floor(导弹索敌距离 × 95%)
        private float patrolTimer;      // 到达航点开始巡逻后的计时（MaxLifetimeSeconds 从这一刻起算）

        // 机载空空导弹（自动对敌空中单位 / 拦截敌导弹；每架飞机按机型挂载数量，如 F/A-18 = AIM-9 ×2）
        private DatabaseWeaponData aamWeapon;
        private int aamAmmo;
        private float aamRangeUnits;
        private float aamFireTimer;

        // 编队与任务分配
        internal class TargetOrder
        {
            internal Vessel target;
            internal int shots;

            internal TargetOrder(Vessel t, int s)
            {
                target = t;
                shots = s;
            }
        }

        private AirSupportSortie sortie;
        private List<TargetOrder> orders = new List<TargetOrder>();
        private int orderIndex;
        private bool standDown; // 单目标情况下未被选中的僚机：到点后直接撤离（途中仍继续飞往航点）
        private float planRefreshTimer;

        // 编队
        private int slotIndex;
        private int groupCount = 1;
        private Vector3 formationOffset;
        private float attackBearingDeg; // 对潜：本机从目标哪个方位（度）接近/投雷，同目标多机按 slot 均匀分布到四周

        // 规避机动 / 热焰弹
        private int flareCharges;
        private float flareCooldown;
        private bool evading;
        private float evadeSide = 1f;
        private float evadeAltSign = 1f; // 规避时交替爬升/俯冲的方向（纵向机动）

        // 被击落后的残骸坠落状态
        private bool shotDown;
        private Vector3 wreckVel;
        private float wreckVy;
        private float wreckSpin;
        private float wreckTimer;
        private GameObject wreckSmoke;

        // 姿态飞行状态：偏航（0=+Z）、俯仰（正=抬头）、滚转（正=右压坡度/右翼下沉）
        private bool attitudeReady;
        private float attYaw;
        private float attPitch;
        private float attBank;
        private const float BankTurnPitchDeg = 8f;   // 大坡度转弯时额外拉杆抬头（度）
        private const float EvadeMaxBankDeg = 78f;   // 规避急转最大坡度（度）
        private const float EvadeAltitudeOffset = 40f; // 规避时上下机动的高度幅度（世界单位）
        private const float MinFlightY = 940f;        // 机动最低高度，避免俯冲入海
        private float evadeSwitchTimer;
        private float evadeHoldTimer;
        private Vector3 evadeThreatPos;
        private int evadeCount;

        internal Vector3 StrikePoint
        {
            get { return strikePoint; }
        }

        // 玩家重标最终航点：Ingress 途中直接改飞新航点；已在航点盘旋（OnStation）的重新进入 Ingress 飞往新航点，
        // 到达新航点后再次进入盘旋（巡逻超时仍从到达航点重新计时）。已进入 Egress 爬升离场的返 false（不回头）。
        internal bool RetargetWaypoint(Vector3 wp)
        {
            if (phase == Phase.Done || phase == Phase.Egress || phase == Phase.Wreck || shotDown)
            {
                return false;
            }
            wp.y = 1000f;
            Vector3 old = strikePoint;
            strikePoint = wp;
            if (phase == Phase.OnStation)
            {
                phase = Phase.Ingress;
                stationTimer = 0f;
                patrolTimer = 0f;
                AirSupportPlugin.Trace("retarget waypoint: " + (data != null ? data.aircraftPrefabName : name) + " slot=" + slotIndex +
                                       " on-station -> ingress old=" + old + " new=" + wp);
            }
            else
            {
                AirSupportPlugin.Trace("retarget waypoint: " + (data != null ? data.aircraftPrefabName : name) + " slot=" + slotIndex +
                                       " phase=" + phase + " old=" + old + " new=" + wp);
            }
            return true;
        }

        internal string DisplayName
        {
            get { return data != null ? data.aircraftPrefabName : gameObject.name; }
        }

        internal int SlotIndex
        {
            get { return slotIndex; }
        }

        internal bool IsDone
        {
            get { return phase == Phase.Done || shotDown; }
        }

        internal bool IsShotDown
        {
            get { return shotDown || (proxy != null && proxy.Durability <= 0f); }
        }

        // 是否还在执行任务（可接收分配：途中或盘旋攻击阶段）；已进入离场的不再参与弹药分配
        internal bool CanTakeOrders
        {
            get { return phase == Phase.Ingress || phase == Phase.OnStation; }
        }

        internal int RemainingAmmo
        {
            get { return ammo; }
        }

        // 本机当前雷达/搜索半径（码）：对舰=机型雷达（受 ShipSearchRadiusYards 收窄），对潜=SubSearchRadiusYards
        internal float SearchRadiusYards
        {
            get { return GetSearchRadiusYards(); }
        }

        // 数据链探测半径（码）：优先用机型雷达距离，无雷达时回退到当前搜索半径
        internal float DataLinkRangeYards
        {
            get
            {
                float r = radarRangeYards;
                if (r <= 0f)
                {
                    r = GetSearchRadiusYards();
                }
                return r;
            }
        }

        // 数据链：是否有任一在场且仍在任务中的支援机（Ingress/OnStation）用自身雷达覆盖该点
        internal static int DetectByAny(Vector3 worldPos, out float rangeYards)
        {
            rangeYards = 0f;
            if (Instances.Count == 0)
            {
                return -1;
            }
            float scale = GameDataManager.yardsScale;
            if (scale <= 0f)
            {
                scale = 75.13f;
            }
            foreach (KeyValuePair<GameObject, AirSupportAircraft> kv in Instances)
            {
                AirSupportAircraft ac = kv.Value;
                if (ac == null || !ac.CanTakeOrders)
                {
                    continue;
                }
                float r = ac.DataLinkRangeYards;
                if (r <= 0f)
                {
                    continue;
                }
                float rangeUnits = r / scale;
                Vector3 p = ac.transform.position;
                float dx = p.x - worldPos.x;
                float dz = p.z - worldPos.z;
                if (dx * dx + dz * dz <= rangeUnits * rangeUnits)
                {
                    rangeYards = r;
                    return ac.SlotIndex;
                }
            }
            return -1;
        }

        internal static bool AnySensing
        {
            get
            {
                foreach (KeyValuePair<GameObject, AirSupportAircraft> kv in Instances)
                {
                    AirSupportAircraft ac = kv.Value;
                    if (ac != null && ac.CanTakeOrders)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        // 飞行速度矢量（本机每帧沿 transform.forward 以 airspeed 位移，供敌导弹提前量使用）
        internal Vector3 Velocity
        {
            get { return transform.forward * airspeed; }
        }

        internal static AirSupportAircraft Find(GameObject go)
        {
            if (go == null)
            {
                return null;
            }
            AirSupportAircraft ac;
            if (Instances.TryGetValue(go, out ac) && ac != null && ac.gameObject != null)
            {
                return ac;
            }
            return null;
        }

        internal void Init(SupportMission m, Vector3 strike, int acID, int wid, int ammoCount, Vessel player,
                           int slot, int groupSize, Vector3 formOffset, AirSupportSortie sortieRef)
        {
            mission = m;
            strikePoint = strike;
            aircraftID = acID;
            weaponID = wid;
            ammo = ammoCount;
            playerVessel = player;
            slotIndex = slot;
            groupCount = Mathf.Max(1, groupSize);
            formationOffset = formOffset;
            attackBearingDeg = slot * 360f / groupCount;
            sortie = sortieRef;
            flareCharges = Mathf.Max(0, AirSupportPlugin.FlareCharges);
            flareCooldown = 0f;
            data = UIFunctions.globaluifunctions.database.databaseaircraftdata[aircraftID];
            weapon = UIFunctions.globaluifunctions.database.databaseweapondata[weaponID];

            float gts = GameDataManager.globalTranslationSpeed;
            float gsm = UIFunctions.globaluifunctions.gamedatamanager.globalSpeedModifier;
            airspeed = data.cruiseSpeed / 10f * gts;
            if (gsm > 0.0001f)
            {
                airspeed /= gsm;
            }
            airspeed *= AirSupportPlugin.SpeedFactor;
            if (airspeed < 1f)
            {
                airspeed = 5f;
            }
            turnRate = AirSupportPlugin.TurnRateDegPerSec;
            radarRangeYards = ResolveRadarRangeYards(data);
            weaponRangeYards = ResolveWeaponRangeYards(weapon);
            seekerRangeYards = ResolveSeekerRangeYards(weapon);
            attackRangeYards = ResolveAttackRangeYards();
            ResolveAamLoadout(data);
            phase = Phase.Ingress;
            attitudeReady = false;
            attPitch = 0f;
            attBank = 0f;
            evadeAltSign = 1f;

            try
            {
                AudioSource a = GetComponent<AudioSource>();
                if (a != null)
                {
                    a.Play();
                }
            }
            catch (Exception)
            {
            }

            AirSupportPlugin.Trace("aircraft init " + data.aircraftPrefabName + " slot=" + slot + "/" + groupSize +
                                  " mission=" + m + " weapon=" + weapon.weaponPrefabName +
                                  " ammo=" + ammo + " airspeed=" + airspeed.ToString("F2") + " entry=" + transform.position +
                                  " strike=" + strikePoint + " formOffset=" + formationOffset +
                                  " climbAlt=" + AirSupportPlugin.EgressClimbAltitude.ToString("F0") +
                                  " radarRange=" + (radarRangeYards > 0f ? radarRangeYards.ToString("F0") + "yd" : "none") +
                                  " weaponRange=" + (weaponRangeYards > 0f ? weaponRangeYards.ToString("F0") + "yd" : "none") +
                                  " seekerRange=" + (seekerRangeYards > 0f ? seekerRangeYards.ToString("F0") + "yd" : "none") +
                                  " attackRange=" + attackRangeYards.ToString("F0") + "yd patrolLimit=" +
                                  AirSupportPlugin.MaxLifetimeSeconds.ToString("F0") + "s" +
                                  " bearing=" + attackBearingDeg.ToString("F0") + "deg" +
                                  " searchRadius=" + GetSearchRadiusYards().ToString("F0") + "yd flares=" + flareCharges +
                                  " aam=" + (aamWeapon != null ? aamWeapon.weaponPrefabName + "x" + aamAmmo + " aamRange=" + (aamRangeUnits * GameDataManager.yardsScale).ToString("F0") + "yd" : "none"));
            TryCreateIcon();
            RegisterProxy();
            Instances[gameObject] = this;
        }

        private void Update()
        {
            if (shotDown)
            {
                TickWreck(Time.deltaTime);
                return;
            }
            if (phase == Phase.Done)
            {
                return;
            }
            // 敌方舰艇防空导弹命中会使代理 EpicModPlayerAircraft.Durability 归零
            if (proxy != null && proxy.Durability <= 0f)
            {
                BeginShotDown();
                return;
            }
            float dt = Time.deltaTime;
            if (dt <= 0f)
            {
                UpdateIcon();
                return;
            }
            try
            {
                lifeTimer += dt;
                // 巡逻超时只从“到达航点开始巡逻（OnStation）”起算；入场途中与离场爬升不计时
                if (phase == Phase.OnStation)
                {
                    patrolTimer += dt;
                    if (patrolTimer > AirSupportPlugin.MaxLifetimeSeconds)
                    {
                        Finish("patrol timeout " + patrolTimer.ToString("F0") + "s");
                        return;
                    }
                }
                if (actionTimer > 0f)
                {
                    actionTimer -= dt;
                }
                // 编队统一分配目标与弹药：每 0.4 秒检查目标列表/在场飞机是否变化，变化时重算
                if (sortie != null && phase != Phase.Egress)
                {
                    planRefreshTimer -= dt;
                    if (planRefreshTimer <= 0f)
                    {
                        planRefreshTimer = 0.4f;
                        sortie.RefreshPlan(this, mission);
                    }
                    SyncTarget();
                }
                if (standDown && phase == Phase.OnStation)
                {
                    StartEgress("single target, stand down");
                }
                UpdateIcon();
                // 机载空空导弹：途中/盘旋阶段自动攻击射程内敌空中单位或拦截来袭导弹
                TickAirToAir(dt);

                // ---- 导弹威胁感知：规避机动 + 自动热焰弹 ----
                if (flareCooldown > 0f)
                {
                    flareCooldown -= dt;
                }
                float threatDist = float.MaxValue;
                Vector3 threatPos = Vector3.zero;
                if (AirSupportPlugin.FlareEnabled || AirSupportPlugin.EvadeEnabled)
                {
                    threatDist = AirSupportSamPatches.NearestThreatDistance(gameObject, transform.position, out threatPos);
                }
                if (AirSupportPlugin.FlareEnabled && threatDist <= AirSupportPlugin.FlareReleaseRangeUnits)
                {
                    ReleaseFlaresIfReady(threatDist);
                }
                bool canEvade = AirSupportPlugin.EvadeEnabled && phase != Phase.Egress;
                bool underThreat = canEvade && threatDist <= AirSupportPlugin.EvadeTriggerDistanceUnits;
                if (underThreat)
                {
                    if (!evading)
                    {
                        StartEvade(threatDist, threatPos);
                    }
                    evadeHoldTimer = 0.8f;
                    evadeThreatPos = threatPos;
                }
                else if (evading)
                {
                    evadeHoldTimer -= dt;
                    if (evadeHoldTimer <= 0f || phase == Phase.Egress)
                    {
                        EndEvade();
                    }
                }
                if (evading && phase != Phase.Egress)
                {
                    // 规避优先：机动避开导弹，但途中/盘旋阶段仍可继续发射/投雷，不因规避中断攻击
                    if (phase == Phase.OnStation)
                    {
                        TickStationActions(dt);
                    }
                    else if (phase == Phase.Ingress)
                    {
                        if (!standDown)
                        {
                            if (ammo <= 0)
                            {
                                StartEgress("ammo out");
                            }
                            else if (target != null && !target.isSinking)
                            {
                                TryAttackCurrentTarget();
                            }
                        }
                    }
                    if (phase != Phase.Egress)
                    {
                        TickEvade(dt);
                    }
                    return;
                }

                switch (phase)
                {
                    case Phase.Ingress:
                        TickIngress(dt);
                        break;
                    case Phase.OnStation:
                        TickOnStation(dt);
                        break;
                    case Phase.Egress:
                        TickEgress(dt);
                        break;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aircraft update error: " + e);
                Finish("exception");
            }
        }

        // ======================= 阶段逻辑 =======================

        // 编队分配：由 AirSupportSortie 写入本机的目标/弹药份额
        internal void SetOrders(List<TargetOrder> newOrders, bool standDownFlag)
        {
            orders = newOrders ?? new List<TargetOrder>();
            orderIndex = 0;
            standDown = standDownFlag;
            SyncTarget();
            string desc = "";
            if (standDown)
            {
                desc = "STAND-DOWN(single target)";
            }
            else if (orders.Count == 0)
            {
                desc = "(no target)";
            }
            else
            {
                for (int i = 0; i < orders.Count; i++)
                {
                    if (i > 0)
                    {
                        desc += ", ";
                    }
                    Vessel vt = orders[i].target;
                    desc += (vt != null ? vt.name : "?") + "x" + orders[i].shots;
                }
            }
            if (mission == SupportMission.SubStrike && !standDown && orders.Count > 0)
            {
                desc += " bearing=" + attackBearingDeg.ToString("F0") + "deg";
            }
            AirSupportPlugin.Trace("orders " + data.aircraftPrefabName + " slot=" + slotIndex + " phase=" + phase + ": " + desc);
        }

        // 从分配表中取出当前有效目标；跳过已用完份额或已沉没的目标
        private void SyncTarget()
        {
            while (orders != null && orderIndex < orders.Count)
            {
                TargetOrder o = orders[orderIndex];
                if (o == null || o.shots <= 0 || o.target == null || o.target.isSinking)
                {
                    orderIndex++;
                    continue;
                }
                target = o.target;
                return;
            }
            target = null;
        }

        // 消耗一枚弹药并推进到下一个分配目标
        private void ConsumeShot()
        {
            ammo--;
            if (orders != null && orderIndex < orders.Count)
            {
                orders[orderIndex].shots--;
                if (orders[orderIndex].shots <= 0)
                {
                    orderIndex++;
                }
            }
            SyncTarget();
        }

        private void EnterOnStation()
        {
            phase = Phase.OnStation;
            stationTimer = 0f;
            patrolTimer = 0f;
            actionTimer = 0f;
            AirSupportPlugin.Trace("on station " + data.aircraftPrefabName + " slot=" + slotIndex + " at " + transform.position +
                                  " life=" + lifeTimer.ToString("F0") + "s patrolLimit=" + AirSupportPlugin.MaxLifetimeSeconds.ToString("F0") + "s");
        }

        // 对当前分配目标尝试开火/投雷（与所处阶段无关：途中、盘旋、规避中都可用）
        private void TryAttackCurrentTarget()
        {
            if (target == null || target.isSinking || ammo <= 0 || actionTimer > 0f)
            {
                return;
            }
            Vector3 tp = target.transform.position;
            tp.y = 1000f;
            float distXZ = XZDist(transform.position, tp);
            if (mission == SupportMission.SubStrike)
            {
                if (distXZ < AirSupportPlugin.TorpedoDropRadiusUnits)
                {
                    DropAntiSubTorpedo(target, distXZ);
                    ConsumeShot();
                    actionTimer = 0.9f;
                    if (ammo <= 0)
                    {
                        StartEgress("ammo out");
                    }
                }
            }
            else
            {
                float range = attackRangeYards / GameDataManager.yardsScale;
                if (distXZ < range)
                {
                    LaunchShipMissile(target, distXZ);
                    ConsumeShot();
                    actionTimer = 0.7f;
                    if (ammo <= 0)
                    {
                        StartEgress("ammo out");
                    }
                }
            }
        }

        private void TickIngress(float dt)
        {
            // 编队各机飞向打击点 + 自己的编队位（保持菱形队形进入）
            Vector3 slotPoint = strikePoint + formationOffset;
            slotPoint.y = CruiseY;

            // 单目标情况下未被选中的僚机：途中继续飞往航点；到达航点后直接撤离
            if (standDown)
            {
                Steer(slotPoint, dt);
                if (XZDist(transform.position, slotPoint) < 5f)
                {
                    StartEgress("single target, stand down at waypoint");
                }
                return;
            }
            if (ammo <= 0)
            {
                StartEgress("ammo out");
                return;
            }

            if (target != null && !target.isSinking)
            {
                if (mission == SupportMission.SubStrike)
                {
                    // 途中发现潜艇：先飞向分配给本机的方位进入点，再沿径向切入；进入投雷距离就投
                    SteerSubAttack(target, dt);
                    TryAttackCurrentTarget();
                    return;
                }
                // 途中对舰：继续按航线飞往航点，只要进入发射距离就在途中发射
                Steer(slotPoint, dt);
                TryAttackCurrentTarget();
                if (phase != Phase.Ingress)
                {
                    return;
                }
                if (XZDist(transform.position, slotPoint) < 5f)
                {
                    EnterOnStation();
                }
                return;
            }

            // 还没有分配目标：保持编队飞向航点
            Steer(slotPoint, dt);
            if (XZDist(transform.position, slotPoint) < 5f)
            {
                EnterOnStation();
            }
        }

        private void TickOnStation(float dt)
        {
            TickStationActions(dt);
            if (phase != Phase.OnStation)
            {
                return;
            }
            SteerStation(dt);
        }

        // 只处理计时与武器投放，不做位移（规避机动期间也调用它，保证攻击不中断）
        private void TickStationActions(float dt)
        {
            stationTimer += dt;
            if (standDown)
            {
                return;
            }
            if (ammo <= 0)
            {
                StartEgress("ammo out");
                return;
            }
            if (target == null || target.isSinking)
            {
                target = null;
                if (stationTimer > AirSupportPlugin.SearchTimeSeconds)
                {
                    StartEgress("no target in search time");
                }
                return;
            }
            TryAttackCurrentTarget();
        }

        private void SteerStation(float dt)
        {
            if (target == null || target.isSinking)
            {
                // 各机按自己的相位绕打击点分散盘旋，避免四架叠在一起
                Vector3 off = Quaternion.Euler(0f, stationTimer * 25f + slotIndex * 75f, 0f) * Vector3.forward * (22f + slotIndex * 3f);
                off.y = 0f;
                Steer(strikePoint + off, dt);
                return;
            }
            Vector3 tp = target.transform.position;
            tp.y = 1000f;
            float distXZ = XZDist(transform.position, tp);
            if (mission == SupportMission.SubStrike)
            {
                SteerSubAttack(target, dt);
            }
            else
            {
                float range = attackRangeYards / GameDataManager.yardsScale;
                if (distXZ < range)
                {
                    Vector3 off = Quaternion.Euler(0f, stationTimer * 18f + slotIndex * 75f, 0f) * Vector3.forward * (30f + slotIndex * 4f);
                    off.y = 0f;
                    Steer(strikePoint + off, dt);
                }
                else
                {
                    Steer(tp, dt);
                }
            }
        }

        // 对潜接近路线：各机按 attackBearingDeg 从潜艇四周不同的方位进入，
        // 先飞向「潜艇 + 方位方向 × (投雷半径 + 8)」的进入点，再沿径向切入直到进入投雷距离。
        private void SteerSubAttack(Vessel sub, float dt)
        {
            Vector3 tp = sub.transform.position;
            tp.y = CruiseY;
            float lead = AirSupportPlugin.TorpedoDropRadiusUnits + 8f;
            float br = attackBearingDeg * Mathf.Deg2Rad;
            Vector3 radial = new Vector3(Mathf.Sin(br), 0f, Mathf.Cos(br));
            Vector3 approach = tp + radial * lead;
            float dToApproach = XZDist(transform.position, approach);
            float dToSub = XZDist(transform.position, tp);
            if (dToApproach > 2f && dToSub > lead - 0.5f)
            {
                Steer(approach, dt);
            }
            else
            {
                Steer(tp, dt);
            }
        }

        // 离场：压平机翼、拉起俯仰角接近垂直向上爬升，到 EgressClimbAltitude 高度即视为脱离战场并回收
        private void TickEgress(float dt)
        {
            EnsureAttitude();
            float climbPitch = Mathf.Clamp(AirSupportPlugin.EgressClimbPitchDeg, 45f, 89f);
            attBank = Mathf.MoveTowards(attBank, 0f, Mathf.Max(30f, AirSupportPlugin.FlightRollRateDegPerSec) * dt);
            attPitch = Mathf.MoveTowards(attPitch, climbPitch, Mathf.Max(20f, AirSupportPlugin.FlightPitchRateDegPerSec * 2f) * dt);
            ApplyAttitude();
            transform.position = transform.position + ForwardFromAttitude() * airspeed * dt;
            float goal = Mathf.Max(CruiseY + 10f, AirSupportPlugin.EgressClimbAltitude);
            if (transform.position.y >= goal)
            {
                Finish("climbed out at y=" + transform.position.y.ToString("F0"));
            }
        }

        // ======================= 反导规避与热焰弹 =======================

        private void StartEvade(float threatDist, Vector3 threatPos)
        {
            evading = true;
            evadeCount++;
            evadeHoldTimer = 0.8f;
            evadeThreatPos = threatPos;
            evadeSwitchTimer = Mathf.Max(0.3f, AirSupportPlugin.EvadeIntervalSeconds);
            evadeSide = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            evadeAltSign = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            AirSupportPlugin.Trace("evade start " + data.aircraftPrefabName + " slot=" + slotIndex +
                                  " threatDist=" + threatDist.ToString("F1") + "u (" + (threatDist * GameDataManager.yardsScale).ToString("F0") + "yd)" +
                                  " turnRate=" + (turnRate * Mathf.Max(1f, AirSupportPlugin.EvadeTurnRateScale)).ToString("F0") + "deg/s");
        }

        private void EndEvade()
        {
            if (!evading)
            {
                return;
            }
            evading = false;
            AirSupportPlugin.Trace("evade end " + data.aircraftPrefabName + " slot=" + slotIndex + " phase=" + phase);
        }

        // 规避机动：向威胁方向的垂直方向（beam）做带坡度的急转，并按间隔左右换向；
        // 换向时同时交替爬升/俯冲（纵向机动），由机翼坡度+偏航真实机动，不再水平平移。
        private void TickEvade(float dt)
        {
            evadeSwitchTimer -= dt;
            if (evadeSwitchTimer <= 0f)
            {
                evadeSwitchTimer = Mathf.Max(0.3f, AirSupportPlugin.EvadeIntervalSeconds);
                evadeSide = -evadeSide;
                evadeAltSign = -evadeAltSign;
            }
            Vector3 away = transform.position - evadeThreatPos;
            away.y = 0f;
            if (away.sqrMagnitude < 0.0004f)
            {
                away = -transform.forward;
                away.y = 0f;
            }
            if (away.sqrMagnitude < 0.0004f)
            {
                away = Vector3.forward;
            }
            away.Normalize();
            Vector3 perp = Vector3.Cross(Vector3.up, away);
            if (perp.sqrMagnitude < 0.0004f)
            {
                perp = Vector3.right;
            }
            perp.Normalize();
            Vector3 aim = transform.position + perp * evadeSide * 60f;
            float alt = CruiseY + evadeAltSign * EvadeAltitudeOffset;
            FlyToward(aim, alt, dt, Mathf.Max(1f, AirSupportPlugin.EvadeTurnRateScale), EvadeMaxBankDeg);
        }

        // 来袭导弹进入 FlareReleaseRangeUnits 时自动齐射热焰弹，并让 Sam 补丁判定诱骗
        private void ReleaseFlaresIfReady(float threatDist)
        {
            if (flareCooldown > 0f || flareCharges <= 0)
            {
                return;
            }
            flareCooldown = Mathf.Max(0.1f, AirSupportPlugin.FlareCooldownSeconds);
            int burst = Mathf.Clamp(AirSupportPlugin.FlareBurstSize, 1, 8);
            int used = Mathf.Min(burst, flareCharges);
            if (used <= 0)
            {
                return;
            }
            flareCharges -= used;

            Vector3 back = -transform.forward;
            back.y = 0f;
            if (back.sqrMagnitude < 0.0004f)
            {
                back = -Vector3.forward;
            }
            back.Normalize();
            float baseSpeed = Mathf.Max(1.5f, airspeed * 0.12f);
            for (int i = 0; i < used; i++)
            {
                Vector3 jitter = UnityEngine.Random.insideUnitSphere * 0.35f;
                Vector3 pos = transform.position + back * (0.8f + i * 0.35f) + jitter;
                Vector3 vel = back * (baseSpeed + i * 0.8f) + Vector3.down * (0.6f + 0.25f * i) + UnityEngine.Random.insideUnitSphere * 0.6f;
                SpawnFlare(pos, vel);
            }

            int totalInRange;
            int spoofed = AirSupportSamPatches.TryDecoyMissiles(gameObject, transform.position, used,
                AirSupportPlugin.FlareDecoyChance, AirSupportPlugin.FlareReleaseRangeUnits, out totalInRange);
            AirSupportPlugin.Trace("flares " + data.aircraftPrefabName + " slot=" + slotIndex + " burst=" + used +
                                  " chargesLeft=" + flareCharges + " threatDist=" + threatDist.ToString("F1") + "u" +
                                  " spoofed=" + spoofed + "/" + totalInRange);
        }

        private void SpawnFlare(Vector3 pos, Vector3 vel)
        {
            try
            {
                GameObject go = new GameObject("AirSupportFlare");
                go.transform.position = pos;
                AirSupportFlare f = go.AddComponent<AirSupportFlare>();
                f.Init(vel, 4.0f, 0.28f, new Color(1f, 0.58f, 0.18f, 1f), 1.2f);
            }
            catch (Exception)
            {
            }
        }

        private void StartEgress(string reason)
        {
            if (phase == Phase.Egress || phase == Phase.Done || phase == Phase.Wreck || shotDown)
            {
                return;
            }
            phase = Phase.Egress;
            if (evading)
            {
                evading = false;
            }
            AirSupportPlugin.Trace("egress " + data.aircraftPrefabName + " slot=" + slotIndex + ": " + reason + " at " + transform.position +
                                  " climbAlt=" + AirSupportPlugin.EgressClimbAltitude.ToString("F0") +
                                  " pitch=" + AirSupportPlugin.EgressClimbPitchDeg.ToString("F0") +
                                  " life=" + lifeTimer.ToString("F0") + "s patrol=" + patrolTimer.ToString("F0") + "s");
        }

        // 被击落：不再瞬间消失——转入残骸坠落（冒烟、尾旋、抛物线），落水溅起水柱后再回收
        private void BeginShotDown()
        {
            if (shotDown || phase == Phase.Done)
            {
                return;
            }
            shotDown = true;
            evading = false;
            phase = Phase.Wreck;
            Vector3 fwd = ForwardFromAttitude();
            wreckVel = fwd * airspeed * 0.55f;
            wreckVy = 14f;
            wreckSpin = UnityEngine.Random.Range(140f, 260f) * (UnityEngine.Random.value < 0.5f ? -1f : 1f);
            wreckTimer = 0f;
            AirSupportSamPatches.OnAircraftRemoved(gameObject);
            UnregisterProxy();
            DestroyIcon();
            SpawnWreckSmoke();
            AirSupportPlugin.Trace("shot down " + data.aircraftPrefabName + " slot=" + slotIndex + " at " + transform.position +
                                  " life=" + lifeTimer.ToString("F0") + "s remainingAmmo=" + ammo +
                                  " flaresLeft=" + flareCharges + " evades=" + evadeCount + " -> wreck falling");
        }

        private void SpawnWreckSmoke()
        {
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                if (uf == null || uf.database == null || uf.database.shootDownEffect == null)
                {
                    return;
                }
                wreckSmoke = ObjectPoolManager.CreatePooled(uf.database.shootDownEffect, transform.position, transform.rotation);
                if (wreckSmoke == null)
                {
                    return;
                }
                wreckSmoke.transform.SetParent(transform, true);
                ParticleSystem ps = wreckSmoke.GetComponent<ParticleSystem>();
                if (ps != null)
                {
                    ps.startSize = 0.5f;
                    ps.startLifetime = 15f;
                    ps.maxParticles = 2000;
                }
                DestroyTimer dt = wreckSmoke.GetComponent<DestroyTimer>();
                if (dt != null)
                {
                    dt.enabled = false;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("wreck smoke failed: " + e.Message);
            }
        }

        private void ReleaseWreckSmoke()
        {
            if (wreckSmoke == null)
            {
                return;
            }
            try
            {
                wreckSmoke.transform.SetParent(null, true);
                DestroyTimer dt = wreckSmoke.GetComponent<DestroyTimer>();
                if (dt != null)
                {
                    dt.timer = 60f;
                    dt.enabled = true;
                }
                ParticleSystem ps = wreckSmoke.GetComponent<ParticleSystem>();
                if (ps != null)
                {
                    ps.Stop();
                }
            }
            catch (Exception)
            {
            }
            wreckSmoke = null;
        }

        // 残骸每帧：抛物线坠落 + 尾旋翻滚；落到海面（y<=1000）溅水柱并回收
        private void TickWreck(float dt)
        {
            if (dt <= 0f)
            {
                dt = Time.fixedDeltaTime;
            }
            if (dt <= 0f)
            {
                return;
            }
            wreckTimer += dt;
            wreckVy -= 9f * dt;
            Vector3 vel = wreckVel;
            vel.y = wreckVy;
            Vector3 pos = transform.position + vel * dt;
            if (pos.y <= 1000f && wreckVy < 0f)
            {
                pos.y = 1000f;
                transform.position = pos;
                SpawnWreckSplash(pos);
                ReleaseWreckSmoke();
                AirSupportPlugin.Trace("wreck splashed " + data.aircraftPrefabName + " slot=" + slotIndex +
                                      " at " + pos + " after " + wreckTimer.ToString("F1") + "s");
                Finish("shot down (wreck splashed)");
                return;
            }
            transform.position = pos;
            transform.Rotate(new Vector3(48f * dt, 18f * dt, wreckSpin * dt), Space.Self);
            if (wreckTimer > 15f || pos.y < 900f)
            {
                ReleaseWreckSmoke();
                Finish("shot down (wreck lost)");
            }
        }

        // 落水效果：完全按原生 BoomAir / AircraftDestroyed（直升机/战机坠海）的参数配置 surfacePlumes[0] 各子粒子，
        // 并生成海面油污（oilSlicks[1]）；烟迹由 ReleaseWreckSmoke 脱钩后 60s 自然消散。
        private void SpawnWreckSplash(Vector3 pos)
        {
            UIFunctions uf = UIFunctions.globaluifunctions;
            if (uf == null || uf.database == null)
            {
                return;
            }
            int plumeChildren = 0;
            try
            {
                if (uf.database.surfacePlumes != null && uf.database.surfacePlumes.Length > 0 && uf.database.surfacePlumes[0] != null)
                {
                    GameObject splash = ObjectPoolManager.CreatePooled(uf.database.surfacePlumes[0],
                        new Vector3(pos.x, 1000f, pos.z), Quaternion.identity);
                    if (splash != null)
                    {
                        splash.transform.parent = null;
                        splash.transform.localScale = Vector3.one;
                        splash.transform.localRotation = Quaternion.Euler(0f, UnityEngine.Random.Range(120f, 240f), 0f);
                        ParticleSystem root = splash.GetComponent<ParticleSystem>();
                        if (root != null)
                        {
                            root.startSize = 0f;
                        }
                        DestroyTimer dt = splash.GetComponent<DestroyTimer>();
                        if (dt != null)
                        {
                            dt.timer = 50f;
                            dt.enabled = true;
                        }
                        // 与原生 BoomAir 完全一致的 9 个子粒子参数（水柱、水雾、浪花、涟漪等）
                        plumeChildren = splash.transform.childCount;
                        ConfigureSplashChild(splash, 0, 0.75f, 0.2f, 2.5f, -1f, 2f, true, default(Vector3), false, default(Vector3), false);
                        ConfigureSplashChild(splash, 1, 1f, 1f, 1f, -1f, 0f, false, default(Vector3), false, default(Vector3), false);
                        ConfigureSplashChild(splash, 2, 0.5f, 0.7f, 5f, 0f, 1f, true, Vector3.one, true, new Vector3(0f, 0.2f, 0f), true);
                        ConfigureSplashChild(splash, 3, 0.5f, 0.7f, 5f, 0.2f, 1f, true, Vector3.one, true, new Vector3(0f, 0.2f, 0f), true);
                        ConfigureSplashChild(splash, 4, 0.75f, 0.02f, 0.5f, -1f, 2f, true, default(Vector3), false, default(Vector3), false);
                        ConfigureSplashChild(splash, 5, 0.5f, -1f, -1f, -1f, 0f, false, new Vector3(0.5f, 0.5f, 0.5f), true, default(Vector3), false);
                        ConfigureSplashChild(splash, 6, 0.5f, -1f, -1f, -1f, 0f, false, new Vector3(0.5f, 0.5f, 0.5f), true, Vector3.zero, true);
                        ConfigureSplashChild(splash, 7, 0.5f, -1f, -1f, -1f, 0f, false, new Vector3(0.5f, 0.5f, 0.5f), true, Vector3.zero, true);
                        ConfigureSplashChild(splash, 8, 0.5f, 0.6f, 2f, -1f, 0f, false, new Vector3(0.5f, 0.5f, 0.5f), true, Vector3.zero, true);
                        splash.SetActive(true);
                        // 重新播放一遍，确保对象池取出的粒子从第 0 帧开始喷发
                        ParticleSystem[] pss = splash.GetComponentsInChildren<ParticleSystem>(true);
                        for (int i = 0; i < pss.Length; i++)
                        {
                            if (pss[i] != null)
                            {
                                pss[i].Play(true);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("wreck splash failed: " + e.Message);
            }
            bool oil = false;
            try
            {
                if (uf.database.oilSlicks != null && uf.database.oilSlicks.Length > 1 && uf.database.oilSlicks[1] != null)
                {
                    oil = ObjectPoolManager.CreatePooled(uf.database.oilSlicks[1], new Vector3(pos.x, 1000f, pos.z),
                        Quaternion.Euler(0f, GameDataManager.smokeAngle, 0f)) != null;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("wreck oil slick failed: " + e.Message);
            }
            AirSupportPlugin.Trace("wreck splash fx at (" + pos.x.ToString("F0") + ", 1000, " + pos.z.ToString("F0") + "): plume children=" +
                                  plumeChildren + " oilSlick=" + oil + " smokeReleased=" + (wreckSmoke != null));
        }

        // 按原生 BoomAir 的做法设置 surfacePlumes[0] 单个子粒子；负值/空标记表示沿用预制体原值
        private static void ConfigureSplashChild(GameObject splash, int index, float startSize, float playbackSpeed, float startLifetime,
            float startDelay, float maxParticleSize, bool setMaxParticleSize, Vector3 localScale, bool setLocalScale,
            Vector3 localPos, bool setLocalPos)
        {
            if (splash == null || index < 0 || index >= splash.transform.childCount)
            {
                return;
            }
            Transform c = splash.transform.GetChild(index);
            if (c == null)
            {
                return;
            }
            if (startSize >= 0f || playbackSpeed >= 0f || startLifetime >= 0f || startDelay >= -0.5f)
            {
                ParticleSystem ps = c.GetComponent<ParticleSystem>();
                if (ps != null)
                {
                    if (startSize >= 0f) ps.startSize = startSize;
                    if (playbackSpeed >= 0f) ps.playbackSpeed = playbackSpeed;
                    if (startLifetime >= 0f) ps.startLifetime = startLifetime;
                    if (startDelay >= -0.5f) ps.startDelay = Mathf.Max(0f, startDelay);
                }
            }
            if (setMaxParticleSize)
            {
                ParticleSystemRenderer pr = c.GetComponent<ParticleSystemRenderer>();
                if (pr != null)
                {
                    pr.maxParticleSize = maxParticleSize;
                }
            }
            if (setLocalScale)
            {
                c.localScale = localScale;
            }
            if (setLocalPos)
            {
                c.localPosition = localPos;
            }
        }

        private void Finish(string reason)
        {
            if (phase == Phase.Done)
            {
                return;
            }
            if (wreckSmoke != null)
            {
                ReleaseWreckSmoke();
            }
            phase = Phase.Done;
            AirSupportSamPatches.OnAircraftRemoved(gameObject);
            AirSupportPlugin.Trace("despawn " + data.aircraftPrefabName + " slot=" + slotIndex + ": " + reason + " at " + transform.position +
                                  " life=" + lifeTimer.ToString("F0") + "s patrol=" + patrolTimer.ToString("F0") + "s remainingAmmo=" + ammo +
                                  " flaresLeft=" + flareCharges + " evades=" + evadeCount);
            RestoreCameraIfFollowing();
            UnregisterProxy();
            DestroyIcon();
            UnityEngine.Object.Destroy(gameObject);
        }

        private void OnDestroy()
        {
            Instances.Remove(gameObject);
        }

        // 若当前相机正跟随本机（F4 选中过），销毁前把镜头交还玩家潜艇，避免相机跟随已销毁目标
        private void RestoreCameraIfFollowing()
        {
            try
            {
                if (ManualCameraZoom.target != transform)
                {
                    return;
                }
                Vessel pv = playerVessel;
                if (pv == null && GameDataManager.playervesselsonlevel != null && GameDataManager.playervesselsonlevel.Length > 0)
                {
                    pv = GameDataManager.playervesselsonlevel[0];
                }
                if (pv == null)
                {
                    return;
                }
                if (UIFunctions.globaluifunctions != null && UIFunctions.globaluifunctions.skyobjectcenterer != null)
                {
                    UIFunctions.globaluifunctions.skyobjectcenterer.ForceSkyboxPosition(pv.transform);
                }
                if (pv.databaseshipdata != null)
                {
                    ManualCameraZoom.minDistance = pv.databaseshipdata.minCameraDistance;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("restore camera failed: " + e.Message);
            }
        }

        // 注册一个禁用状态的 EpicModPlayerAircraft 代理到原生 PlayerAircraft 列表：
        //  - 原生 F4（Camera To Aircraft）遍历 ActivePlayerAircraft，因此可选中支援机视角；
        //  - 原生 Enemy_AntiAirMissile 也只遍历 ActivePlayerAircraft，于是敌舰防空导弹会拦截支援机，
        //    命中后把 Durability 置 0，由 Update 里检测并结束架次（shot down）。
        private void RegisterProxy()
        {
            try
            {
                RegisterProxyInternal();
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("register proxy failed: " + e);
                proxy = null;
            }
        }

        private void RegisterProxyInternal()
        {
            durability = Mathf.Max(1f, AirSupportPlugin.AircraftDurability);
            proxy = gameObject.AddComponent<EpicModPlayerAircraft>();
            proxy.enabled = false;
            proxy.databaseaircraftdata = data;
            proxy.meshHolder = transform;
            proxy.vessel = playerVessel;
            proxy.controller = EpicModPlayerAircraftController.PlayerAircraftController;
            proxy.State = "AircraftFollow";
            proxy.AircraftTransitable = false;
            proxy.IsAirborne = true;
            proxy.Durability = durability;
            proxy.weaponIndex = 0;
            proxy.weaponCounts = data.torpedoNumbers != null ? (int[])data.torpedoNumbers.Clone() : new int[0];
            proxy.Waypoints = new List<Vector3>();
            proxy.TacMapIcon = icon;
            EpicModPlayerAircraft.PlayerAircraft.Add(proxy);
            AirSupportPlugin.Trace("proxy registered: durability=" + durability + " state=" + proxy.State);
        }

        private void UnregisterProxy()
        {
            if (proxy == null)
            {
                return;
            }
            try
            {
                proxy.IsAirborne = false;
                proxy.TacMapIcon = null;
                EpicModPlayerAircraft.PlayerAircraft.Remove(proxy);
            }
            catch (Exception)
            {
            }
            proxy = null;
        }

        // ======================= 目标搜索 =======================

        // 读取机型配置的雷达距离：aircraft.txt 的 RADAR=<sensors.txt 的 RADARModel> → sensors.txt 的 RADARRange（单位：码）。
        // 机型写 RADAR=FALSE 时 radarID = -1，返回 0。
        private static float ResolveRadarRangeYards(DatabaseAircraftData d)
        {
            try
            {
                if (d == null || d.radarID < 0)
                {
                    return 0f;
                }
                DatabaseRADARData[] arr = UIFunctions.globaluifunctions.database.databaseradardata;
                if (arr == null || d.radarID >= arr.Length || arr[d.radarID] == null)
                {
                    return 0f;
                }
                float r = arr[d.radarID].radarRange;
                return r > 0f ? r : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        // 读取机载武器的最大射程：weapons.txt 的 WeaponRanges（导弹取上限，即 rangeInYards，单位码）。
        private static float ResolveWeaponRangeYards(DatabaseWeaponData w)
        {
            try
            {
                if (w == null)
                {
                    return 0f;
                }
                float r = w.rangeInYards;
                if (r <= 0f && w.missileFiringRange.y > 0f)
                {
                    r = w.missileFiringRange.y;
                }
                return r > 0f ? r : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        // 读取机载导弹的索敌距离：weapons.txt 的 SensorRange（单位码，如 usn_agm-88 = 30000），
        // 对应 DatabaseWeaponData.actualSensorRange（内部世界单位）；sensorRange 缺失时用 actualSensorRange 换算回码。
        private static float ResolveSeekerRangeYards(DatabaseWeaponData w)
        {
            try
            {
                if (w == null)
                {
                    return 0f;
                }
                float r = w.sensorRange;
                if (r <= 0f && w.actualSensorRange > 0f)
                {
                    r = w.actualSensorRange * GameDataManager.yardsScale;
                }
                return r > 0f ? r : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        // 对舰开火距离（码）：cfg > 0 用手动值；否则取机载导弹索敌距离的 95% 并向下取整
        // （如 usn_agm-88 索敌距离 30000 → 28500 码）：保证开火时目标已在导弹导引头作用距离内，且飞机有足够时间转向。
        private float ResolveAttackRangeYards()
        {
            float cfg = AirSupportPlugin.LaunchRangeYards;
            if (cfg > 0f)
            {
                return cfg;
            }
            if (seekerRangeYards > 0f)
            {
                return Mathf.Floor(seekerRangeYards * 0.95f);
            }
            if (weaponRangeYards > 0f)
            {
                return Mathf.Floor(weaponRangeYards * 2f / 3f);
            }
            return 12000f;
        }

        // ======================= 机载空空导弹 =======================

        // 从机型挂载里找空空导弹：TorpedoTypes/TorpedoNumbers 中 WeaponType=MISSILE 且 HomeSettings 含 AIRCRAFT 或 MISSILE 的武器
        // （usn_f18：usn_agm-88 ×8 + usn_aim-9 ×2 → 识别出 usn_aim-9 ×2；usn_p3c 只有鱼雷 → 无空空弹）
        private void ResolveAamLoadout(DatabaseAircraftData d)
        {
            aamWeapon = null;
            aamAmmo = 0;
            aamRangeUnits = 0f;
            try
            {
                if (d == null || d.torpedoIDs == null)
                {
                    return;
                }
                Database db = UIFunctions.globaluifunctions.database;
                if (db == null || db.databaseweapondata == null)
                {
                    return;
                }
                for (int i = 0; i < d.torpedoIDs.Length; i++)
                {
                    int wid = d.torpedoIDs[i];
                    if (wid < 0 || wid >= db.databaseweapondata.Length)
                    {
                        continue;
                    }
                    DatabaseWeaponData w = db.databaseweapondata[wid];
                    if (w == null || w.weaponType != "MISSILE" || w.homeSettings == null)
                    {
                        continue;
                    }
                    bool antiAir = Array.IndexOf(w.homeSettings, "AIRCRAFT") >= 0 || Array.IndexOf(w.homeSettings, "MISSILE") >= 0;
                    if (!antiAir)
                    {
                        continue;
                    }
                    int num = d.torpedoNumbers != null && i < d.torpedoNumbers.Length ? d.torpedoNumbers[i] : 1;
                    if (num <= 0)
                    {
                        continue;
                    }
                    aamWeapon = w;
                    aamAmmo = num;
                    aamRangeUnits = ResolveAamRangeUnits(w);
                    return;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("resolve aam loadout failed: " + e.Message);
            }
        }

        // 空空导弹交战距离（世界单位）：cfg AamRangeYards > 0 用手动值；
        // 否则取武器 SensorRange 与最大射程 rangeInYards 的较小值（usn_aim-9：SensorRange 30000 码 → ≈399 单位）
        private static float ResolveAamRangeUnits(DatabaseWeaponData w)
        {
            float yards = AirSupportPlugin.AamRangeYards;
            if (yards <= 0f && w != null)
            {
                float sensor = w.sensorRange;
                if (sensor <= 0f && w.actualSensorRange > 0f)
                {
                    sensor = w.actualSensorRange * GameDataManager.yardsScale;
                }
                float maxR = w.rangeInYards;
                if (sensor > 0f && maxR > 0f)
                {
                    yards = Mathf.Min(sensor, maxR);
                }
                else if (sensor > 0f)
                {
                    yards = sensor;
                }
                else if (maxR > 0f)
                {
                    yards = maxR;
                }
            }
            if (yards <= 0f)
            {
                yards = 25000f;
            }
            return yards / GameDataManager.yardsScale;
        }

        // 自动使用空空导弹：每 0.2 秒扫一次，发现射程内敌方导弹（优先）或敌方空中单位就由 AirSupportAam 发 1 发；
        // 目标由 AirSupportAam 的全局 Engaged 表占位，保证每个敌方单位同一时间只被分配 1 发。
        private void TickAirToAir(float dt)
        {
            if (!AirSupportPlugin.AamEnabled || aamWeapon == null || aamAmmo <= 0 || aamRangeUnits <= 0f)
            {
                return;
            }
            if (phase != Phase.Ingress && phase != Phase.OnStation)
            {
                return;
            }
            if (aamFireTimer > 0f)
            {
                aamFireTimer -= dt;
                return;
            }
            string desc = AirSupportAam.TryLaunch(this, aamWeapon, aamRangeUnits);
            if (desc == null)
            {
                return;
            }
            aamAmmo--;
            aamFireTimer = Mathf.Max(0.1f, AirSupportPlugin.AamFireIntervalSeconds);
            AirSupportPlugin.Trace("aam launched " + aamWeapon.weaponPrefabName + " from " + data.aircraftPrefabName +
                                   " slot=" + slotIndex + " -> " + desc + " aamLeft=" + aamAmmo);
        }

        // 目标统计半径（码）：
        //   对舰：只跟随雷达（cfg 可手动收窄，但不超雷达）。雷达范围专门用于统计目标数/分摊弹药，
        //         与开火距离无关——开火距离见 attackRangeYards（默认取导弹索敌距离 SensorRange 的 95% 向下取整）。
        //   对潜：雷达探不到潜艇，仍用 cfg（<=0 回退 15000）。
        private float GetSearchRadiusYards()
        {
            if (mission == SupportMission.ShipStrike)
            {
                float cfg = AirSupportPlugin.ShipSearchRadiusYards;
                if (radarRangeYards > 0f)
                {
                    return cfg > 0f ? Mathf.Min(cfg, radarRangeYards) : radarRangeYards;
                }
                return cfg > 0f ? cfg : 20000f;
            }
            float subCfg = AirSupportPlugin.SubSearchRadiusYards;
            return subCfg > 0f ? subCfg : 15000f;
        }

        // ======================= 武器投放 =======================

        private void DropAntiSubTorpedo(Vessel sub, float distXZ)
        {
            try
            {
                DatabaseWeaponData w = weapon;
                if (w == null || w.weaponObject == null)
                {
                    AirSupportPlugin.WarnMsg("sub strike: weapon object is null id=" + weaponID);
                    return;
                }
                Vector3 p = transform.position;
                p.y = 1000f;
                GameObject go = UnityEngine.Object.Instantiate(w.weaponObject, p, Quaternion.identity) as GameObject;
                if (go == null)
                {
                    return;
                }
                go.SetActive(true);
                Torpedo t = go.GetComponent<Torpedo>();
                if (t == null)
                {
                    AirSupportPlugin.WarnMsg("sub strike: weapon has no Torpedo component: " + w.weaponPrefabName);
                    UnityEngine.Object.Destroy(go);
                    return;
                }
                t.whichNavy = 0;
                t.databaseweapondata = w;
                try
                {
                    t.noSurfaceTargets = UIFunctions.globaluifunctions.combatai.AreHostileShipsInArea();
                }
                catch (Exception)
                {
                    t.noSurfaceTargets = false;
                }
                t.usesParachute = true;
                t.isAirborne = true;
                t.airDropped = true;
                t.interceptMode = "";
                t.vesselFiredFrom = playerVessel;
                // 空投鱼雷落水后先直航一点再开机搜索：把初始航点设为本机投雷点，
                // 落水即满足「到达初始航点」条件并立刻 ActivateTorpedo 进入声自导搜索（否则原生默认 (0,0,0) 会飞向原点）。
                t.initialWaypointPosition = p;
                t.launchPosition = p;
                t.distanceToWaypoint = 0f;
                t.InitialiseTorpedo();
                t.cruiseYValue = 999f;
                t.searchYValue = 999f;
                t.actualCurrentSpeed = airspeed;
                UIFunctions.globaluifunctions.playerfunctions.sensormanager.AddTorpedoToArray(t);
                AirSupportPlugin.Trace("torpedo dropped " + w.weaponPrefabName + " slot=" + slotIndex + " phase=" + phase +
                                      " target=" + (sub != null ? sub.name : "?") +
                                      " bearing=" + attackBearingDeg.ToString("F0") + "deg" +
                                      " dist=" + distXZ.ToString("F1") + " remaining=" + (ammo - 1));
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("DropAntiSubTorpedo failed: " + e);
            }
        }

        private void LaunchShipMissile(Vessel targetShip, float distXZ)
        {
            try
            {
                DatabaseWeaponData w = weapon;
                if (w == null || w.weaponObject == null)
                {
                    AirSupportPlugin.WarnMsg("ship strike: weapon object is null id=" + weaponID);
                    return;
                }
                // 导弹必须朝目标方向发射：之前用 Quaternion.identity 固定朝世界 +Z，飞机没转对方向时导弹会直射入海
                Vector3 launchPos = transform.position;
                launchPos.y = 1000f; // 姿态飞行后机头俯仰会改变机体高度，导弹起飞点仍固定在 1000 高度层
                Vector3 aimPos = launchPos;
                float headingErr = 0f;
                if (targetShip != null)
                {
                    aimPos = targetShip.transform.position;
                    aimPos.y = 1000f;
                }
                Vector3 launchDir = aimPos - launchPos;
                launchDir.y = 0f;
                if (launchDir.sqrMagnitude < 0.0001f)
                {
                    launchDir = transform.forward;
                    launchDir.y = 0f;
                }
                if (launchDir.sqrMagnitude < 0.0001f)
                {
                    launchDir = Vector3.forward;
                }
                launchDir.Normalize();
                headingErr = Vector3.Angle(transform.forward, launchDir);
                GameObject go = UnityEngine.Object.Instantiate(w.weaponObject, launchPos, Quaternion.LookRotation(launchDir, Vector3.up)) as GameObject;
                if (go == null)
                {
                    return;
                }
                go.SetActive(true);
                Torpedo t = go.GetComponent<Torpedo>();
                if (t == null)
                {
                    AirSupportPlugin.WarnMsg("ship strike: weapon has no Torpedo component: " + w.weaponPrefabName);
                    UnityEngine.Object.Destroy(go);
                    return;
                }
                t.whichNavy = 0;
                t.databaseweapondata = w;
                try
                {
                    t.noSurfaceTargets = UIFunctions.globaluifunctions.combatai.AreHostileShipsInArea();
                }
                catch (Exception)
                {
                    t.noSurfaceTargets = false;
                }
                t.usesParachute = true;
                t.isAirborne = true;
                t.airDropped = true;
                t.interceptMode = HomeInterceptMode(w);
                t.vesselFiredFrom = playerVessel;
                // 原生空射导弹飞向 initialWaypointPosition 并在中途开机搜索；之前未赋值导致默认飞向世界原点。
                // 这里把初始航点设为发射瞬间的目标位置，配合朝目标的发射朝向，让导弹直接扑向目标并由导引头锁定。
                if (targetShip != null)
                {
                    t.initialWaypointPosition = new Vector3(aimPos.x, 1000f, aimPos.z);
                }
                t.launchPosition = launchPos;
                t.distanceToWaypoint = 0f;
                t.InitialiseTorpedo();
                // 原版对舰导弹的选目标逻辑不看发射时瞄的是谁，会按舰队优先级把所有导弹都拉向同一艘舰；
                // 这里登记「这枚导弹 → 本机分配的目标舰」，由 AirSupportTorpedoPatches 锁定它只追这一艘。
                AirSupportTorpedoPatches.TrackMissile(t, targetShip);
                AirSupportTorpedoPatches.PurgeIfNeeded();
                t.actualCurrentSpeed = data.cruiseSpeed * 0.754444f * 0.014556103f;
                UIFunctions.globaluifunctions.playerfunctions.sensormanager.AddTorpedoToArray(t);
                AirSupportPlugin.Trace("missile launched " + w.weaponPrefabName + " slot=" + slotIndex + " phase=" + phase +
                                      " interceptMode=" + t.interceptMode +
                                      " target=" + (targetShip != null ? targetShip.name : "?") +
                                      " dist=" + distXZ.ToString("F1") + " headingErr=" + headingErr.ToString("F0") + "deg" +
                                      " aim=" + new Vector3(aimPos.x, 1000f, aimPos.z) +
                                      " remaining=" + (ammo - 1));
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("LaunchShipMissile failed: " + e);
            }
        }

        private static string HomeInterceptMode(DatabaseWeaponData w)
        {
            try
            {
                if (w.homeSettings != null)
                {
                    if (Array.IndexOf(w.homeSettings, "AIRCRAFT") >= 0)
                    {
                        return "AIRCRAFT";
                    }
                    if (Array.IndexOf(w.homeSettings, "MISSILE") >= 0)
                    {
                        return "MISSILE";
                    }
                    if (Array.IndexOf(w.homeSettings, "SHIP") >= 0)
                    {
                        return "SHIP";
                    }
                }
            }
            catch (Exception)
            {
            }
            return "";
        }

        // ======================= 飞行 =======================

        // ---- 姿态飞行：真姿态（偏航/俯仰/滚转）驱动，位置沿机头指向前进 ----
        private void EnsureAttitude()
        {
            if (attitudeReady)
            {
                return;
            }
            attitudeReady = true;
            attYaw = Mathf.Repeat(transform.eulerAngles.y, 360f);
            attPitch = 0f;
            attBank = 0f;
        }

        private Vector3 ForwardFromAttitude()
        {
            float y = attYaw * Mathf.Deg2Rad;
            float p = attPitch * Mathf.Deg2Rad;
            float cp = Mathf.Cos(p);
            return new Vector3(Mathf.Sin(y) * cp, Mathf.Sin(p), Mathf.Cos(y) * cp);
        }

        private void ApplyAttitude()
        {
            transform.rotation = Quaternion.Euler(-attPitch, attYaw, -attBank);
        }

        // 朝目标点做姿态机动飞行：
        //   水平：小偏角只做轻微偏航偏转；偏角大时先压坡度（滚转）用机翼转弯，坡度越大转弯越快；
        //   纵向：按高度差抬头爬升/低头俯冲，大坡度转弯时额外拉杆抬头（纵横向耦合机动）；
        //   位移沿当前机头姿态方向（3D），不再保持同一高度水平平移。
        private void FlyToward(Vector3 targetPos, float targetAlt, float dt, float turnScale, float maxBankDeg)
        {
            EnsureAttitude();
            Vector3 pos = transform.position;
            Vector3 to = targetPos - pos;
            to.y = 0f;

            float rate = Mathf.Max(1f, turnRate) * Mathf.Max(0.1f, turnScale);
            float bankWant = 0f;
            float pullUp = 0f;
            if (to.sqrMagnitude > 0.0001f)
            {
                to.Normalize();
                float desiredYaw = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
                float dYaw = Mathf.DeltaAngle(attYaw, desiredYaw);
                // 目标坡度：偏角 30° 以上压满坡度；更小的偏角只做轻微偏转
                bankWant = Mathf.Clamp(dYaw / 30f, -1f, 1f) * Mathf.Max(10f, maxBankDeg);
                float rollFactor = Mathf.Clamp01(Mathf.Abs(attBank) / Mathf.Max(1f, maxBankDeg));
                float yawRate = rate * (0.45f + 0.55f * rollFactor);
                float step = Mathf.Clamp(dYaw, -yawRate * dt, yawRate * dt);
                attYaw = Mathf.Repeat(attYaw + step, 360f);
                // 大坡度转弯拉杆抬头（纵向机动）
                pullUp = BankTurnPitchDeg * rollFactor * Mathf.Clamp01(Mathf.Abs(dYaw) / 20f);
            }
            attBank = Mathf.MoveTowards(attBank, bankWant, Mathf.Max(30f, AirSupportPlugin.FlightRollRateDegPerSec) * dt);

            float altErr = targetAlt - pos.y;
            float maxPitch = Mathf.Max(8f, AirSupportPlugin.FlightMaxPitchDeg);
            float pitchWant = Mathf.Clamp(altErr * 0.55f, -maxPitch, maxPitch) + pullUp;
            pitchWant = Mathf.Clamp(pitchWant, -maxPitch - 4f, maxPitch + BankTurnPitchDeg);
            attPitch = Mathf.MoveTowards(attPitch, pitchWant, Mathf.Max(8f, AirSupportPlugin.FlightPitchRateDegPerSec) * dt);

            ApplyAttitude();
            Vector3 np = pos + ForwardFromAttitude() * airspeed * dt;
            if (np.y < MinFlightY)
            {
                np.y = MinFlightY;
            }
            transform.position = np;
        }

        private void Steer(Vector3 targetPos, float dt)
        {
            FlyToward(targetPos, CruiseY, dt, 1f, Mathf.Max(12f, AirSupportPlugin.FlightMaxBankDeg));
        }

        private static float XZDist(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // ======================= 战术地图图标 =======================

        private static TacticalMap GetTm()
        {
            UIFunctions uf = UIFunctions.globaluifunctions;
            if (uf == null || uf.playerfunctions == null || uf.playerfunctions.sensormanager == null)
            {
                return null;
            }
            return uf.playerfunctions.sensormanager.tacticalmap;
        }

        private void TryCreateIcon()
        {
            try
            {
                TacticalMap tm = GetTm();
                if (tm == null || tm.torpedoMapContactObject == null)
                {
                    return;
                }
                GameObject go = ObjectPoolManager.CreatePooled(tm.torpedoMapContactObject, Vector3.zero, Quaternion.identity);
                if (go == null)
                {
                    return;
                }
                icon = go.GetComponent<MapContact>();
                if (icon == null)
                {
                    return;
                }
                icon.enabled = false;
                icon.positionMarkerQueue = new Queue<Transform>();
                icon.contactNumberOfMoves = 0;
                icon.flashIconTimer = 0f;
                if (icon.contactText != null)
                {
                    icon.contactText.text = data.aircraftName;
                    icon.contactText.color = Color.white;
                    icon.contactText.gameObject.SetActive(true);
                }
                if (icon.shipDisplayIcon != null)
                {
                    if (TacticalMapIcon.mapAircraftIcon != null)
                    {
                        icon.shipDisplayIcon.sprite = TacticalMapIcon.mapAircraftIcon;
                    }
                    icon.shipDisplayIcon.color = tm.navyColors != null && tm.navyColors.Length > 0 ? tm.navyColors[0] : Color.white;
                    icon.shipDisplayIcon.gameObject.SetActive(true);
                }
                if (icon.sensorConeLines != null)
                {
                    for (int i = 0; i < icon.sensorConeLines.Length; i++)
                    {
                        if (icon.sensorConeLines[i] != null)
                        {
                            icon.sensorConeLines[i].gameObject.SetActive(false);
                        }
                    }
                }
                go.name = "AirSupportIcon_" + data.aircraftPrefabName;
                go.SetActive(true);
                if (tm.tacmapscroller != null)
                {
                    go.transform.SetParent(tm.tacmapscroller, false);
                }
                UpdateIcon();
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("icon create failed: " + e.Message);
                icon = null;
            }
        }

        private void UpdateIcon()
        {
            if (icon == null)
            {
                return;
            }
            TacticalMap tm = GetTm();
            if (tm == null)
            {
                return;
            }
            try
            {
                if (tm.tacmapscroller != null && icon.transform.parent != tm.tacmapscroller)
                {
                    icon.transform.SetParent(tm.tacmapscroller, false);
                }
                float z = tm.zoomFactor;
                float ortho = tm.orthFactor;
                Vector3 p = transform.position;
                icon.transform.localPosition = new Vector3(p.x * z, p.z * z, -5f);
                if (icon.shipDisplayIcon != null)
                {
                    icon.shipDisplayIcon.transform.rotation = Quaternion.Euler(0f, 180f, transform.eulerAngles.y);
                    if (!icon.shipDisplayIcon.gameObject.activeSelf)
                    {
                        icon.shipDisplayIcon.gameObject.SetActive(true);
                    }
                }
                // 与原生飞机图标完全一致：尺寸与文字缩放随 orthFactor 变化（战术地图缩放时保持屏幕观感一致）
                if (icon.shipRectTransform != null)
                {
                    float sz = tm.iconSize * ortho;
                    Vector2 cur = icon.shipRectTransform.sizeDelta;
                    if (Mathf.Abs(cur.x - sz) > 0.01f || Mathf.Abs(cur.y - sz) > 0.01f)
                    {
                        icon.shipRectTransform.sizeDelta = new Vector2(sz, sz);
                    }
                }
                if (icon.contactText != null)
                {
                    float ts = ortho * tm.textSize;
                    icon.contactText.transform.localScale = new Vector3(ts, ts, ts);
                    icon.contactText.transform.localPosition = new Vector3(0f, tm.textYOffset * ortho, 0f);
                }
            }
            catch (Exception)
            {
            }
        }

        private void DestroyIcon()
        {
            if (icon == null)
            {
                return;
            }
            try
            {
                ObjectPoolManager.DestroyPooled(icon.gameObject);
            }
            catch (Exception)
            {
                if (icon != null)
                {
                    UnityEngine.Object.Destroy(icon.gameObject);
                }
            }
            icon = null;
        }
    }
}
