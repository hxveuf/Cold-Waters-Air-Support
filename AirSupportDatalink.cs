using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 数据链：把支援机雷达/搜索发现的目标实时同步到玩家的战术地图。
    /// 跟踪三类目标（只做地图显示，不修改原生传感器/TMA 状态）：
    ///   1) 敌水面舰艇 / 潜艇（Vessel）：原生红色舰艇接触（tm.shipContact 模板：舰种剪影 + 舰级名）；
    ///   2) 敌直升机 / 敌固定翼飞机：橙色空中单位图标（TacticalMapIcon.mapHelicopterIcon / mapAircraftIcon），实时跟随；
    ///   3) 敌导弹（飞行中）：EpicModWeapon（含舰艇防空导弹 EpicModSurfaceToAirMissile）与原生 Torpedo 导弹，
    ///      实时位置 + 朝向 + 位置轨迹点（tm.positionMarkerTorpedo_enemy）。
    /// 发现规则：任一在场支援机（Ingress/OnStation）的雷达/搜索半径覆盖到目标即建立接触；
    /// 接触一旦建立便持续更新（目标移动、转向、沉没/被摧毁才移除），切关/销毁战术地图时自动清理。
    /// </summary>
    internal static class AirSupportDatalink
    {
        private enum Kind
        {
            Ship = 0,
            Heli = 1,
            Air = 2,
            Missile = 3
        }

        private class Contact
        {
            internal Kind kind;
            internal Vessel vessel;          // Ship
            internal Helicopter heli;        // Heli
            internal Aircraft aircraft;      // Air
            internal Torpedo torpedo;        // Missile（原生 Torpedo）
            internal Component epicWeapon;   // Missile（EpicModWeapon 派生，如 EpicModSurfaceToAirMissile）
            internal int key;                // 目标 GameObject 实例 ID
            internal string label;
            internal MapContact icon;
            internal readonly List<Transform> trail = new List<Transform>();
            internal float trailTimer;
            internal bool linkSource;        // 数据链/支援机雷达来源（持续到目标失效）
            internal bool satSource;         // 卫星侦察来源（卫星覆盖结束后若仅此来源则移除）
            internal int satStamp;           // 最近一次被卫星扫描命中的批次号
        }

        private static readonly List<Contact> contacts = new List<Contact>();
        private static readonly HashSet<int> trackedKeys = new HashSet<int>();
        private static TacticalMap boundMap;
        private static bool warnedError;
        private static bool warnedRadarError;
        private static bool warnedSatError;

        // ---- 电子侦察卫星 ----
        private static bool satActive;
        private static Vector3 satCenter;
        private static float satRadiusYards;
        private static float satScanTimer;
        private static int satGen;
        private static int satShips;
        private static int satAirs;
        private static int satMissiles;

        internal static int SatelliteShipCount { get { return satShips; } }
        internal static int SatelliteAirCount { get { return satAirs; } }
        internal static int SatelliteMissileCount { get { return satMissiles; } }

        // ---- EpicModWeapon 反射（EpicModWeapon 为 internal 类型） ----
        private static bool epicInit;
        private static PropertyInfo propWeapons;
        private static PropertyInfo propWhichNavy;
        private static PropertyInfo propWeaponData;
        private static PropertyInfo propIsDestroyed;
        private static string lastEpicError;

        // ======================= 上报入口（架次雷达/搜索扫描调用） =======================

        internal static void ReportTargets(List<Vessel> targets, string source)
        {
            if (targets == null)
            {
                return;
            }
            for (int i = 0; i < targets.Count; i++)
            {
                AddShip(targets[i], "sortie " + source);
            }
        }

        internal static int ContactCount
        {
            get { return contacts.Count; }
        }

        private static Contact FindContact(int key)
        {
            for (int i = 0; i < contacts.Count; i++)
            {
                if (contacts[i].key == key)
                {
                    return contacts[i];
                }
            }
            return null;
        }

        // 已有接触被雷达/架次再次发现：标记为数据链来源（卫星结束后仍保留）
        private static void MarkLink(int key)
        {
            Contact c = FindContact(key);
            if (c != null)
            {
                c.linkSource = true;
            }
        }

        private static void AddShip(Vessel v, string how)
        {
            if (v == null || v.databaseshipdata == null)
            {
                return;
            }
            int key = v.gameObject.GetInstanceID();
            Contact existing = FindContact(key);
            if (existing != null)
            {
                existing.linkSource = true;
                return;
            }
            Contact c = new Contact();
            c.kind = Kind.Ship;
            c.vessel = v;
            c.key = key;
            c.label = ContactName(v);
            c.linkSource = true;
            trackedKeys.Add(key);
            contacts.Add(c);
            AirSupportPlugin.Trace("datalink: new contact " + v.name + " class=" + c.label + " (" + how + ")" +
                                  " at " + v.transform.position);
        }

        private static void AddAir(GameObject go, Helicopter heli, Aircraft aircraft, Kind kind, int slot, float rangeYards)
        {
            if (go == null)
            {
                return;
            }
            int key = go.GetInstanceID();
            Contact existing = FindContact(key);
            if (existing != null)
            {
                existing.linkSource = true;
                return;
            }
            Contact c = new Contact();
            c.kind = kind;
            c.heli = heli;
            c.aircraft = aircraft;
            c.key = key;
            c.label = AirUnitName(go);
            c.linkSource = true;
            trackedKeys.Add(key);
            contacts.Add(c);
            AirSupportPlugin.Trace("datalink: new air contact " + (kind == Kind.Heli ? "helicopter " : "aircraft ") + c.label +
                                  " detected by slot=" + slot + " radar=" + rangeYards.ToString("F0") + "yd" +
                                  " at " + go.transform.position);
        }

        private static void AddTorpedoMissile(Torpedo t, int slot, float rangeYards)
        {
            if (t == null)
            {
                return;
            }
            int key = t.gameObject.GetInstanceID();
            Contact existing = FindContact(key);
            if (existing != null)
            {
                existing.linkSource = true;
                return;
            }
            Contact c = new Contact();
            c.kind = Kind.Missile;
            c.torpedo = t;
            c.key = key;
            string wn = t.databaseweapondata != null ? t.databaseweapondata.weaponPrefabName : "?";
            c.label = wn + (t.antiAirMode ? " (SAM)" : " (missile)");
            c.linkSource = true;
            trackedKeys.Add(key);
            contacts.Add(c);
            AirSupportPlugin.Trace("datalink: new missile contact " + c.label +
                                  " detected by slot=" + slot + " radar=" + rangeYards.ToString("F0") + "yd" +
                                  " at " + t.transform.position);
        }

        private static void AddEpicMissile(Component comp, DatabaseWeaponData w, bool isSam, int slot, float rangeYards)
        {
            if (comp == null)
            {
                return;
            }
            int key = comp.gameObject.GetInstanceID();
            Contact existing = FindContact(key);
            if (existing != null)
            {
                existing.linkSource = true;
                return;
            }
            Contact c = new Contact();
            c.kind = Kind.Missile;
            c.epicWeapon = comp;
            c.key = key;
            string wn = w != null ? w.weaponPrefabName : "?";
            c.label = wn + (isSam ? " (SAM)" : " (missile)");
            c.linkSource = true;
            trackedKeys.Add(key);
            contacts.Add(c);
            AirSupportPlugin.Trace("datalink: new missile contact " + c.label +
                                  " detected by slot=" + slot + " radar=" + rangeYards.ToString("F0") + "yd" +
                                  " at " + comp.transform.position);
        }

        // ======================= 每帧驱动 =======================

        internal static void Tick()
        {
            TacticalMap tm = GetTm();
            if (tm == null || tm.torpedoMapContactObject == null || tm.shipContact == null || tm.tacmapscroller == null)
            {
                if (boundMap != null)
                {
                    ClearAll();
                }
                return;
            }
            if (tm != boundMap)
            {
                ClearAll();
                boundMap = tm;
            }
            try
            {
                ScanRadarContacts(tm);
            }
            catch (Exception e)
            {
                if (!warnedRadarError)
                {
                    warnedRadarError = true;
                    AirSupportPlugin.WarnMsg("datalink radar scan failed: " + e.Message);
                }
            }
            UpdateContacts(tm);
        }

        // 雷达探测：敌舰、敌直升机/敌机、敌导弹（原生 Torpedo + EpicModWeapon）
        private static void ScanRadarContacts(TacticalMap tm)
        {
            if (!AirSupportAircraft.AnySensing)
            {
                return;
            }
            float range;
            int slot;

            // 1) 敌水面舰艇（水下潜艇由对潜架次的搜索扫描上报）
            Vessel[] vessels = GameDataManager.enemyvesselsonlevel;
            if (vessels != null)
            {
                for (int i = 0; i < vessels.Length; i++)
                {
                    Vessel v = vessels[i];
                    if (v == null || v.isSinking || v.databaseshipdata == null)
                    {
                        continue;
                    }
                    string st = v.databaseshipdata.shipType;
                    if (st == "SUBMARINE" || st == "BIOLOGIC" || st == "OILRIG" || v.transform.position.y <= 999.9f)
                    {
                        continue;
                    }
                    if (trackedKeys.Contains(v.gameObject.GetInstanceID()))
                    {
                        MarkLink(v.gameObject.GetInstanceID());
                        continue;
                    }
                    slot = AirSupportAircraft.DetectByAny(v.transform.position, out range);
                    if (slot >= 0)
                    {
                        AddShip(v, "radar slot=" + slot + " radar=" + range.ToString("F0") + "yd");
                    }
                }
            }

            UIFunctions uf = UIFunctions.globaluifunctions;
            CombatAI cai = uf != null ? uf.combatai : null;

            // 2) 敌直升机
            if (cai != null && cai.enemyHelicopters != null)
            {
                for (int i = 0; i < cai.enemyHelicopters.Length; i++)
                {
                    Helicopter h = cai.enemyHelicopters[i];
                    if (h == null || h.durability <= 0f || !h.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    if (trackedKeys.Contains(h.gameObject.GetInstanceID()))
                    {
                        MarkLink(h.gameObject.GetInstanceID());
                        continue;
                    }
                    Vector3 p = h.helibody != null ? h.helibody.position : h.transform.position;
                    slot = AirSupportAircraft.DetectByAny(p, out range);
                    if (slot >= 0)
                    {
                        AddAir(h.gameObject, h, null, Kind.Heli, slot, range);
                    }
                }
            }

            // 3) 敌固定翼飞机
            if (cai != null && cai.enemyAircraft != null)
            {
                for (int i = 0; i < cai.enemyAircraft.Length; i++)
                {
                    Aircraft a = cai.enemyAircraft[i];
                    if (a == null || a.durability <= 0f || !a.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    if (trackedKeys.Contains(a.gameObject.GetInstanceID()))
                    {
                        MarkLink(a.gameObject.GetInstanceID());
                        continue;
                    }
                    slot = AirSupportAircraft.DetectByAny(a.transform.position, out range);
                    if (slot >= 0)
                    {
                        AddAir(a.gameObject, null, a, Kind.Air, slot, range);
                    }
                }
            }

            // 4) 敌方导弹（原生 Torpedo：舰射/空射反舰导弹等）
            SensorManager sm = uf != null && uf.playerfunctions != null ? uf.playerfunctions.sensormanager : null;
            if (sm != null && sm.torpedoObjects != null)
            {
                for (int i = 0; i < sm.torpedoObjects.Length; i++)
                {
                    Torpedo t = sm.torpedoObjects[i];
                    if (t == null || t.databaseweapondata == null || !t.databaseweapondata.isMissile || t.whichNavy == 0)
                    {
                        continue;
                    }
                    if (t.shotDown || t.destroyMe || t.hasSplashed || !t.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    if (trackedKeys.Contains(t.gameObject.GetInstanceID()))
                    {
                        MarkLink(t.gameObject.GetInstanceID());
                        continue;
                    }
                    slot = AirSupportAircraft.DetectByAny(t.transform.position, out range);
                    if (slot >= 0)
                    {
                        AddTorpedoMissile(t, slot, range);
                    }
                }
            }

            // 5) 敌方导弹（EpicModWeapon：含 EpicModSurfaceToAirMissile 防空导弹）
            try
            {
                if (!epicInit)
                {
                    InitEpicReflection();
                }
                if (propWeapons != null)
                {
                    IEnumerable list = propWeapons.GetValue(null, null) as IEnumerable;
                    if (list != null)
                    {
                        foreach (object item in list)
                        {
                            Component comp = item as Component;
                            if (comp == null || !comp.gameObject.activeInHierarchy)
                            {
                                continue;
                            }
                            int navy = propWhichNavy != null ? (int)propWhichNavy.GetValue(item, null) : 0;
                            if (navy == 0)
                            {
                                continue;
                            }
                            DatabaseWeaponData w = propWeaponData != null ? propWeaponData.GetValue(item, null) as DatabaseWeaponData : null;
                            if (w == null || (!w.isMissile && w.weaponType != "MISSILE"))
                            {
                                continue;
                            }
                            bool destroyed = propIsDestroyed != null && (bool)propIsDestroyed.GetValue(item, null);
                            if (destroyed)
                            {
                                continue;
                            }
                            int key = comp.gameObject.GetInstanceID();
                            if (trackedKeys.Contains(key))
                            {
                                MarkLink(key);
                                continue;
                            }
                            slot = AirSupportAircraft.DetectByAny(comp.transform.position, out range);
                            if (slot >= 0)
                            {
                                bool isSam = comp.GetType().Name.IndexOf("SurfaceToAir", StringComparison.OrdinalIgnoreCase) >= 0;
                                AddEpicMissile(comp, w, isSam, slot, range);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                string msg = e.Message;
                if (msg != lastEpicError)
                {
                    lastEpicError = msg;
                    AirSupportPlugin.WarnMsg("datalink epic missile scan failed: " + msg);
                }
            }
        }

        // ======================= 电子侦察卫星 =======================

        // 由 AirSupportSatellite 每帧调用：active=true 时在侦察圆内持续扫描并建立/刷新「卫星来源」接触；
        // active=false 时结束覆盖——仅由卫星发现且未被数据链/雷达再次确认的接触全部移除。
        internal static void TickSatellite(bool active, Vector3 center, float radiusYards)
        {
            if (!active)
            {
                EndSatelliteInternal();
                return;
            }
            bool justStarted = !satActive;
            satActive = true;
            satCenter = center;
            satRadiusYards = radiusYards;
            satScanTimer -= Time.deltaTime;
            if (justStarted || satScanTimer <= 0f)
            {
                satScanTimer = 0.25f;
                try
                {
                    ScanSatContacts();
                }
                catch (Exception e)
                {
                    if (!warnedSatError)
                    {
                        warnedSatError = true;
                        AirSupportPlugin.WarnMsg("datalink satellite scan failed: " + e.Message);
                    }
                }
            }
        }

        private static float XZDistSq(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return dx * dx + dz * dz;
        }

        // 卫星侦察扫描：海面舰艇、敌直升机/敌固定翼飞机、敌方导弹（原生 Torpedo + EpicModWeapon）。
        // 全部按真实位置绘制，不依赖雷达/声呐，也不要求有支援机在场；舰艇接触强制最高解析度（舰级名 + 舰种剪影）。
        private static void ScanSatContacts()
        {
            satGen++;
            UIFunctions uf = UIFunctions.globaluifunctions;
            if (uf == null)
            {
                return;
            }
            float radiusUnits = satRadiusYards / Mathf.Max(0.001f, GameDataManager.yardsScale);
            float r2 = radiusUnits * radiusUnits;

            // 1) 海面舰艇（不含潜艇、生物、钻井平台）
            Vessel[] vessels = GameDataManager.enemyvesselsonlevel;
            if (vessels != null)
            {
                for (int i = 0; i < vessels.Length; i++)
                {
                    Vessel v = vessels[i];
                    if (v == null || v.isSinking || v.isCapsizing || v.databaseshipdata == null)
                    {
                        continue;
                    }
                    string st = v.databaseshipdata.shipType;
                    if (st == "SUBMARINE" || st == "BIOLOGIC" || st == "OILRIG" || v.transform.position.y <= 999.9f)
                    {
                        continue;
                    }
                    if (XZDistSq(v.transform.position, satCenter) > r2)
                    {
                        continue;
                    }
                    TouchSatShip(v);
                }
            }

            CombatAI cai = uf.combatai;

            // 2) 敌直升机
            if (cai != null && cai.enemyHelicopters != null)
            {
                for (int i = 0; i < cai.enemyHelicopters.Length; i++)
                {
                    Helicopter h = cai.enemyHelicopters[i];
                    if (h == null || h.durability <= 0f || !h.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    Vector3 p = h.helibody != null ? h.helibody.position : h.transform.position;
                    if (XZDistSq(p, satCenter) > r2)
                    {
                        continue;
                    }
                    TouchSatAir(h.gameObject, h, null, Kind.Heli);
                }
            }

            // 3) 敌固定翼飞机
            if (cai != null && cai.enemyAircraft != null)
            {
                for (int i = 0; i < cai.enemyAircraft.Length; i++)
                {
                    Aircraft a = cai.enemyAircraft[i];
                    if (a == null || a.durability <= 0f || !a.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    if (XZDistSq(a.transform.position, satCenter) > r2)
                    {
                        continue;
                    }
                    TouchSatAir(a.gameObject, null, a, Kind.Air);
                }
            }

            SensorManager sm = uf.playerfunctions != null ? uf.playerfunctions.sensormanager : null;

            // 4) 敌方导弹（原生 Torpedo：舰射/空射反舰导弹等）
            if (sm != null && sm.torpedoObjects != null)
            {
                for (int i = 0; i < sm.torpedoObjects.Length; i++)
                {
                    Torpedo t = sm.torpedoObjects[i];
                    if (t == null || t.databaseweapondata == null || !t.databaseweapondata.isMissile || t.whichNavy == 0)
                    {
                        continue;
                    }
                    if (t.shotDown || t.destroyMe || t.hasSplashed || !t.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    if (XZDistSq(t.transform.position, satCenter) > r2)
                    {
                        continue;
                    }
                    TouchSatTorpedo(t);
                }
            }

            // 5) 敌方导弹（EpicModWeapon：含 EpicModSurfaceToAirMissile 防空导弹）
            try
            {
                if (!epicInit)
                {
                    InitEpicReflection();
                }
                if (propWeapons != null)
                {
                    IEnumerable list = propWeapons.GetValue(null, null) as IEnumerable;
                    if (list != null)
                    {
                        foreach (object item in list)
                        {
                            Component comp = item as Component;
                            if (comp == null || !comp.gameObject.activeInHierarchy)
                            {
                                continue;
                            }
                            int navy = propWhichNavy != null ? (int)propWhichNavy.GetValue(item, null) : 0;
                            if (navy == 0)
                            {
                                continue;
                            }
                            DatabaseWeaponData w = propWeaponData != null ? propWeaponData.GetValue(item, null) as DatabaseWeaponData : null;
                            if (w == null || (!w.isMissile && w.weaponType != "MISSILE"))
                            {
                                continue;
                            }
                            bool destroyed = propIsDestroyed != null && (bool)propIsDestroyed.GetValue(item, null);
                            if (destroyed)
                            {
                                continue;
                            }
                            if (XZDistSq(comp.transform.position, satCenter) > r2)
                            {
                                continue;
                            }
                            bool isSam = comp.GetType().Name.IndexOf("SurfaceToAir", StringComparison.OrdinalIgnoreCase) >= 0;
                            TouchSatEpic(comp, w, isSam);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                string msg = e.Message;
                if (msg != lastEpicError)
                {
                    lastEpicError = msg;
                    AirSupportPlugin.WarnMsg("datalink satellite epic missile scan failed: " + msg);
                }
            }

            // 清理：本轮未再被卫星扫到的卫星接触——有数据链来源则降级保留，仅卫星来源则移除（离开半径/沉没/被击落）
            for (int i = contacts.Count - 1; i >= 0; i--)
            {
                Contact c = contacts[i];
                if (c.satSource && c.satStamp != satGen)
                {
                    if (c.linkSource)
                    {
                        c.satSource = false;
                    }
                    else
                    {
                        RemoveContactAt(i);
                    }
                }
            }

            satShips = 0;
            satAirs = 0;
            satMissiles = 0;
            for (int i = 0; i < contacts.Count; i++)
            {
                Contact c = contacts[i];
                if (!c.satSource)
                {
                    continue;
                }
                if (c.kind == Kind.Ship)
                {
                    satShips++;
                }
                else if (c.kind == Kind.Missile)
                {
                    satMissiles++;
                }
                else
                {
                    satAirs++;
                }
            }
        }

        private static void TouchSatShip(Vessel v)
        {
            if (v == null || v.databaseshipdata == null)
            {
                return;
            }
            int key = v.gameObject.GetInstanceID();
            Contact c = FindContact(key);
            if (c == null)
            {
                c = new Contact();
                c.kind = Kind.Ship;
                c.vessel = v;
                c.key = key;
                c.label = ContactName(v);
                trackedKeys.Add(key);
                contacts.Add(c);
                AirSupportPlugin.Trace("datalink: satellite ship contact " + v.name + " class=" + c.label +
                                       " (forced max resolution) at " + v.transform.position);
            }
            c.satSource = true;
            c.satStamp = satGen;
        }

        private static void TouchSatAir(GameObject go, Helicopter heli, Aircraft aircraft, Kind kind)
        {
            if (go == null)
            {
                return;
            }
            int key = go.GetInstanceID();
            Contact c = FindContact(key);
            if (c == null)
            {
                c = new Contact();
                c.kind = kind;
                c.heli = heli;
                c.aircraft = aircraft;
                c.key = key;
                c.label = AirUnitName(go);
                trackedKeys.Add(key);
                contacts.Add(c);
                AirSupportPlugin.Trace("datalink: satellite air contact " + (kind == Kind.Heli ? "helicopter " : "aircraft ") +
                                       c.label + " at " + go.transform.position);
            }
            c.satSource = true;
            c.satStamp = satGen;
        }

        private static void TouchSatTorpedo(Torpedo t)
        {
            if (t == null)
            {
                return;
            }
            int key = t.gameObject.GetInstanceID();
            Contact c = FindContact(key);
            if (c == null)
            {
                c = new Contact();
                c.kind = Kind.Missile;
                c.torpedo = t;
                c.key = key;
                string wn = t.databaseweapondata != null ? t.databaseweapondata.weaponPrefabName : "?";
                c.label = wn + (t.antiAirMode ? " (SAM)" : " (missile)");
                trackedKeys.Add(key);
                contacts.Add(c);
                AirSupportPlugin.Trace("datalink: satellite missile contact " + c.label + " at " + t.transform.position);
            }
            c.satSource = true;
            c.satStamp = satGen;
        }

        private static void TouchSatEpic(Component comp, DatabaseWeaponData w, bool isSam)
        {
            if (comp == null)
            {
                return;
            }
            int key = comp.gameObject.GetInstanceID();
            Contact c = FindContact(key);
            if (c == null)
            {
                c = new Contact();
                c.kind = Kind.Missile;
                c.epicWeapon = comp;
                c.key = key;
                string wn = w != null ? w.weaponPrefabName : "?";
                c.label = wn + (isSam ? " (SAM)" : " (missile)");
                trackedKeys.Add(key);
                contacts.Add(c);
                AirSupportPlugin.Trace("datalink: satellite missile contact " + c.label + " at " + comp.transform.position);
            }
            c.satSource = true;
            c.satStamp = satGen;
        }

        private static void EndSatelliteInternal()
        {
            if (!satActive)
            {
                return;
            }
            satActive = false;
            int removed = 0;
            int kept = 0;
            for (int i = contacts.Count - 1; i >= 0; i--)
            {
                Contact c = contacts[i];
                if (!c.satSource)
                {
                    continue;
                }
                if (c.linkSource)
                {
                    c.satSource = false;
                    kept++;
                }
                else
                {
                    RemoveContactAt(i);
                    removed++;
                }
            }
            satShips = 0;
            satAirs = 0;
            satMissiles = 0;
            AirSupportPlugin.Trace("datalink: satellite ended removed=" + removed + " keptByLink=" + kept);
        }

        private static void InitEpicReflection()
        {
            epicInit = true;
            try
            {
                Type t = typeof(Enemy_AntiAirMissile).Assembly.GetType("EpicModWeapon");
                if (t == null)
                {
                    return;
                }
                propWeapons = t.GetProperty("Weapons", BindingFlags.Static | BindingFlags.Public);
                propWhichNavy = t.GetProperty("WhichNavy", BindingFlags.Instance | BindingFlags.Public);
                propWeaponData = t.GetProperty("DatabaseWeaponData", BindingFlags.Instance | BindingFlags.Public);
                propIsDestroyed = t.GetProperty("IsDestroyed", BindingFlags.Instance | BindingFlags.Public);
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("datalink epic reflection failed: " + e.Message);
            }
        }

        private static void UpdateContacts(TacticalMap tm)
        {
            for (int i = contacts.Count - 1; i >= 0; i--)
            {
                Contact c = contacts[i];
                bool keep;
                try
                {
                    keep = UpdateContact(tm, c);
                }
                catch (Exception e)
                {
                    if (!warnedError)
                    {
                        warnedError = true;
                        AirSupportPlugin.WarnMsg("datalink icon update failed: " + e.Message);
                    }
                    keep = c.icon == null;
                }
                if (!keep)
                {
                    RemoveContactAt(i);
                }
            }
        }

        internal static void ClearAll()
        {
            for (int i = 0; i < contacts.Count; i++)
            {
                DestroyContactVisuals(contacts[i]);
            }
            contacts.Clear();
            trackedKeys.Clear();
            boundMap = null;
            satActive = false;
            satScanTimer = 0f;
            satShips = 0;
            satAirs = 0;
            satMissiles = 0;
        }

        private static void RemoveContactAt(int index)
        {
            Contact c = contacts[index];
            contacts.RemoveAt(index);
            trackedKeys.Remove(c.key);
            DestroyContactVisuals(c);
        }

        private static void DestroyContactVisuals(Contact c)
        {
            DestroyIcon(c.icon);
            c.icon = null;
            for (int i = 0; i < c.trail.Count; i++)
            {
                DestroyPooledObject(c.trail[i] != null ? c.trail[i].gameObject : null);
            }
            c.trail.Clear();
        }

        private static void DestroyIcon(MapContact icon)
        {
            if (icon != null)
            {
                DestroyPooledObject(icon.gameObject);
            }
        }

        private static void DestroyPooledObject(GameObject go)
        {
            if (go == null)
            {
                return;
            }
            try
            {
                ObjectPoolManager.DestroyPooled(go);
            }
            catch (Exception)
            {
                if (go != null)
                {
                    UnityEngine.Object.Destroy(go);
                }
            }
        }

        private static TacticalMap GetTm()
        {
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                if (uf == null || uf.playerfunctions == null || uf.playerfunctions.sensormanager == null)
                {
                    return null;
                }
                return uf.playerfunctions.sensormanager.tacticalmap;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ======================= 图标创建与刷新 =======================

        // 原生配色：navyColors[0]=PlayerColor，[1]=EnemyColor，[2]=NeutralColor；此前误用 [2] 导致数据链目标显示为绿色
        private static Color EnemyColor(TacticalMap tm)
        {
            if (tm != null && tm.navyColors != null && tm.navyColors.Length > 1)
            {
                return tm.navyColors[1];
            }
            return new Color(1f, 0.32f, 0.28f, 1f);
        }

        private static Color EnemyAirColor(TacticalMap tm)
        {
            if (tm != null && tm.navyColors != null && tm.navyColors.Length > 1)
            {
                return tm.navyColors[1];
            }
            return new Color(1f, 0.65f, 0.15f, 1f);
        }

        private static string ContactName(Vessel v)
        {
            try
            {
                if (v.databaseshipdata != null && !string.IsNullOrEmpty(v.databaseshipdata.shipclass))
                {
                    return v.databaseshipdata.shipclass;
                }
            }
            catch (Exception)
            {
            }
            return v.name;
        }

        private static string AirUnitName(GameObject go)
        {
            try
            {
                Aircraft a = go.GetComponent<Aircraft>();
                if (a != null && a.databaseaircraftdata != null)
                {
                    return !string.IsNullOrEmpty(a.databaseaircraftdata.aircraftName)
                        ? a.databaseaircraftdata.aircraftName
                        : a.databaseaircraftdata.aircraftPrefabName;
                }
                Helicopter h = go.GetComponent<Helicopter>();
                if (h != null && h.databaseaircraftdata != null)
                {
                    return !string.IsNullOrEmpty(h.databaseaircraftdata.aircraftName)
                        ? h.databaseaircraftdata.aircraftName
                        : h.databaseaircraftdata.aircraftPrefabName;
                }
            }
            catch (Exception)
            {
            }
            return go != null ? go.name : "?";
        }

        private static Sprite ResolveShipSprite(Vessel v)
        {
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                if (uf == null || uf.playerfunctions == null || uf.playerfunctions.sensormanager == null)
                {
                    return null;
                }
                Sprite[] imgs = uf.playerfunctions.sensormanager.sonarPaintImages;
                if (imgs == null || imgs.Length == 0)
                {
                    return null;
                }
                string t = v.databaseshipdata != null ? v.databaseshipdata.shipType : "";
                int idx = 1; // 水面舰
                if (t == "SUBMARINE")
                {
                    idx = 2;
                }
                else if (t == "MERCHANT")
                {
                    idx = 3;
                }
                else if (t == "BIOLOGIC")
                {
                    idx = 0;
                }
                if (idx >= 0 && idx < imgs.Length && imgs[idx] != null)
                {
                    return imgs[idx];
                }
                return imgs.Length > 1 ? imgs[1] : imgs[0];
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Sprite LoadSprite(string path)
        {
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                if (uf == null || uf.textparser == null)
                {
                    return null;
                }
                return uf.textparser.GetSprite(uf.textparser.GetFilePathFromString(path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static MapContact CreateIcon(TacticalMap tm, Contact c)
        {
            try
            {
                GameObject prefab = c.kind == Kind.Ship ? tm.shipContact : tm.torpedoMapContactObject;
                if (prefab == null)
                {
                    return null;
                }
                GameObject go = ObjectPoolManager.CreatePooled(prefab, Vector3.zero, Quaternion.identity);
                if (go == null)
                {
                    return null;
                }
                MapContact icon = go.GetComponent<MapContact>();
                if (icon == null)
                {
                    UnityEngine.Object.Destroy(go);
                    return null;
                }
                icon.positionMarkerQueue = new Queue<Transform>();
                icon.contactNumberOfMoves = 0;
                icon.flashIconTimer = 0f;
                icon.flashIconTime = 0f;
                if (c.kind == Kind.Ship)
                {
                    Color enemy = EnemyColor(tm);
                    if (icon.contactText != null)
                    {
                        icon.contactText.text = c.label;
                        icon.contactText.color = enemy;
                        icon.contactText.raycastTarget = false;
                        icon.contactText.gameObject.SetActive(true);
                    }
                    if (icon.shipDisplayIcon != null)
                    {
                        Sprite sp = ResolveShipSprite(c.vessel);
                        if (sp != null)
                        {
                            icon.shipDisplayIcon.sprite = sp;
                        }
                        icon.shipDisplayIcon.color = enemy;
                        icon.shipDisplayIcon.raycastTarget = false;
                        icon.shipDisplayIcon.gameObject.SetActive(true);
                    }
                    if (icon.contactButton != null)
                    {
                        icon.contactButton.interactable = false;
                    }
                }
                else if (c.kind == Kind.Heli || c.kind == Kind.Air)
                {
                    if (icon.contactText != null)
                    {
                        icon.contactText.text = string.Empty;
                        icon.contactText.gameObject.SetActive(true);
                    }
                    if (icon.shipDisplayIcon != null)
                    {
                        Sprite sp = c.kind == Kind.Heli ? TacticalMapIcon.mapHelicopterIcon : TacticalMapIcon.mapAircraftIcon;
                        if (sp != null)
                        {
                            icon.shipDisplayIcon.sprite = sp;
                        }
                        icon.shipDisplayIcon.color = EnemyAirColor(tm);
                        icon.shipDisplayIcon.raycastTarget = false;
                        icon.shipDisplayIcon.gameObject.SetActive(true);
                    }
                    if (icon.contactButton != null)
                    {
                        icon.contactButton.interactable = false;
                    }
                }
                else
                {
                    bool isSam = false;
                    if (c.torpedo != null)
                    {
                        isSam = c.torpedo.antiAirMode;
                    }
                    else if (c.label != null)
                    {
                        isSam = c.label.IndexOf("(SAM)", StringComparison.Ordinal) >= 0;
                    }
                    if (icon.contactText != null)
                    {
                        icon.contactText.text = string.Empty;
                        icon.contactText.gameObject.SetActive(true);
                    }
                    if (icon.shipDisplayIcon != null)
                    {
                        Sprite sp = LoadSprite(isSam ? "hud/uk/icon_sam.png" : "hud/uk/icon_missile.png");
                        if (sp != null)
                        {
                            icon.shipDisplayIcon.sprite = sp;
                        }
                        Color col = isSam
                            ? new Color(1f, 0.85f, 0.2f, 1f)
                            : (tm.torpedoColors != null && tm.torpedoColors.Length > 2 ? tm.torpedoColors[2] : new Color(1f, 0.53f, 0.6f, 1f));
                        icon.shipDisplayIcon.color = col;
                        icon.shipDisplayIcon.raycastTarget = false;
                        icon.shipDisplayIcon.gameObject.SetActive(true);
                    }
                    if (icon.contactButton != null)
                    {
                        icon.contactButton.interactable = false;
                    }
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
                go.name = "AirSupportDL_" + c.kind + "_" + c.label;
                go.transform.SetParent(tm.tacmapscroller, false);
                go.SetActive(true);
                AirSupportPlugin.Trace("datalink: icon created " + c.kind + " " + c.label +
                                       " sprite=" + (icon.shipDisplayIcon != null && icon.shipDisplayIcon.sprite != null
                                           ? icon.shipDisplayIcon.sprite.name : "null") +
                                       " iconSize=" + (tm.iconSize * tm.orthFactor).ToString("F2"));
                return icon;
            }
            catch (Exception e)
            {
                if (!warnedError)
                {
                    warnedError = true;
                    AirSupportPlugin.WarnMsg("datalink icon create failed: " + e.Message);
                }
                return null;
            }
        }

        private static void PlaceIcon(TacticalMap tm, MapContact icon, Vector3 worldPos, float yawDeg, bool rotate)
        {
            if (icon == null)
            {
                return;
            }
            if (tm.tacmapscroller != null && icon.transform.parent != tm.tacmapscroller)
            {
                icon.transform.SetParent(tm.tacmapscroller, false);
            }
            float z = tm.zoomFactor;
            icon.transform.localPosition = new Vector3(worldPos.x * z, worldPos.z * z, -5f);
            if (rotate && icon.shipDisplayIcon != null)
            {
                icon.shipDisplayIcon.transform.rotation = Quaternion.Euler(0f, 180f, yawDeg);
            }
            float sz = tm.iconSize * tm.orthFactor;
            RectTransform rt = icon.shipRectTransform;
            if (rt == null && icon.shipDisplayIcon != null)
            {
                rt = icon.shipDisplayIcon.rectTransform;
            }
            if (rt != null)
            {
                rt.sizeDelta = new Vector2(sz, sz);
            }
            else if (icon.shipDisplayIcon != null)
            {
                icon.shipDisplayIcon.transform.localScale = new Vector3(sz, sz, sz);
            }
            if (icon.contactText != null && icon.contactText.gameObject.activeSelf && !string.IsNullOrEmpty(icon.contactText.text))
            {
                float ts = tm.orthFactor * tm.textSize;
                icon.contactText.transform.localScale = new Vector3(ts, ts, ts);
                icon.contactText.transform.localPosition = new Vector3(0f, tm.textYOffset * tm.orthFactor, 0f);
            }
        }

        // 返回 false 表示该接触已失效（应移除）
        private static bool UpdateContact(TacticalMap tm, Contact c)
        {
            if (c.icon == null)
            {
                if (!IsAlive(c))
                {
                    return false;
                }
                c.icon = CreateIcon(tm, c);
                if (c.icon == null)
                {
                    return false;
                }
            }
            switch (c.kind)
            {
                case Kind.Ship:
                    return UpdateShip(tm, c);
                case Kind.Heli:
                case Kind.Air:
                    return UpdateAir(tm, c);
                default:
                    return UpdateMissile(tm, c);
            }
        }

        private static bool IsAlive(Contact c)
        {
            switch (c.kind)
            {
                case Kind.Ship:
                    return c.vessel != null;
                case Kind.Heli:
                    return c.heli != null && c.heli.durability > 0f && c.heli.gameObject.activeInHierarchy;
                case Kind.Air:
                    return c.aircraft != null && c.aircraft.durability > 0f && c.aircraft.gameObject.activeInHierarchy;
                default:
                    if (c.torpedo != null)
                    {
                        return !c.torpedo.shotDown && !c.torpedo.destroyMe && !c.torpedo.hasSplashed && c.torpedo.gameObject.activeInHierarchy;
                    }
                    if (c.epicWeapon != null)
                    {
                        if (!c.epicWeapon.gameObject.activeInHierarchy)
                        {
                            return false;
                        }
                        try
                        {
                            if (propIsDestroyed != null && (bool)propIsDestroyed.GetValue(c.epicWeapon, null))
                            {
                                return false;
                            }
                        }
                        catch (Exception)
                        {
                        }
                        return true;
                    }
                    return false;
            }
        }

        // 玩家自身传感器（声呐/雷达）已经识别出该舰时，原生战术地图上已有完整的蓝色接触图标与舰名；
        // 此时把数据链图标隐藏，避免低解析度的数据链图标与原生标识叠在一起。
        private static bool TryEnemyIndex(Vessel v, out int idx)
        {
            idx = -1;
            try
            {
                if (v == null)
                {
                    return false;
                }
                idx = v.vesselListIndex;
                if (idx < 0)
                {
                    Vessel[] arr = GameDataManager.enemyvesselsonlevel;
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            if (arr[i] == v)
                            {
                                idx = i;
                                break;
                            }
                        }
                    }
                }
                return idx >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool NativeShowsShip(Vessel v)
        {
            try
            {
                if (v == null || v.isSinking || v.isCapsizing)
                {
                    return false;
                }
                UIFunctions uf = UIFunctions.globaluifunctions;
                SensorManager sm = uf != null && uf.playerfunctions != null ? uf.playerfunctions.sensormanager : null;
                if (sm == null)
                {
                    return false;
                }
                int idx;
                if (!TryEnemyIndex(v, out idx))
                {
                    return false;
                }
                if (sm.detectedByPlayer != null && idx < sm.detectedByPlayer.Length && sm.detectedByPlayer[idx])
                {
                    return true;
                }
                if (sm.identifiedByPlayer != null && idx < sm.identifiedByPlayer.Length && sm.identifiedByPlayer[idx])
                {
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // 原生接触是否已经达到「识别/分类」等级（高解析度：舰种剪影 + 舰级/舰种名）。
        // 卫星接触强制最高解析度：即使原生只有低解析度的发现接触（detectedByPlayer 但未识别），也继续显示卫星高解析度图标。
        private static bool NativeIdentifiesShip(Vessel v)
        {
            try
            {
                if (v == null || v.isSinking || v.isCapsizing)
                {
                    return false;
                }
                UIFunctions uf = UIFunctions.globaluifunctions;
                SensorManager sm = uf != null && uf.playerfunctions != null ? uf.playerfunctions.sensormanager : null;
                if (sm == null)
                {
                    return false;
                }
                int idx;
                if (!TryEnemyIndex(v, out idx))
                {
                    return false;
                }
                if (sm.identifiedByPlayer != null && idx < sm.identifiedByPlayer.Length && sm.identifiedByPlayer[idx])
                {
                    return true;
                }
                if (sm.classifiedByPlayer != null && idx < sm.classifiedByPlayer.Length && sm.classifiedByPlayer[idx])
                {
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SetActiveIfChanged(MapContact icon, bool active)
        {
            if (icon != null && icon.gameObject.activeSelf != active)
            {
                icon.gameObject.SetActive(active);
            }
        }

        private static bool UpdateShip(TacticalMap tm, Contact c)
        {
            Vessel v = c.vessel;
            if (v == null)
            {
                return false;
            }
            MapContact icon = c.icon;
            // 原生接触已显示（玩家声呐/雷达自己看得到的舰）：数据链图标隐藏，保留跟踪，原生丢失后自动恢复显示。
            // 卫星接触（satSource）强制最高解析度：只要原生还没到识别/分类等级，就保持显示卫星的高解析度图标。
            bool nativeShows = c.satSource ? NativeIdentifiesShip(v) : NativeShowsShip(v);
            SetActiveIfChanged(icon, !nativeShows);
            Vector3 p = v.transform.position;
            PlaceIcon(tm, icon, p, 0f, false);

            bool sunk = v.isSinking || v.isCapsizing;
            if (sunk)
            {
                try
                {
                    UIFunctions uf = UIFunctions.globaluifunctions;
                    Sprite[] imgs = uf != null && uf.playerfunctions != null && uf.playerfunctions.sensormanager != null
                        ? uf.playerfunctions.sensormanager.sonarPaintImages
                        : null;
                    if (imgs != null && imgs.Length > 4 && imgs[4] != null && icon.shipDisplayIcon != null)
                    {
                        icon.shipDisplayIcon.sprite = imgs[4];
                    }
                    if (icon.shipDisplayIcon != null)
                    {
                        icon.shipDisplayIcon.color = tm.sunkColor;
                        icon.shipDisplayIcon.transform.rotation = Quaternion.identity;
                        if (!icon.shipDisplayIcon.gameObject.activeSelf)
                        {
                            icon.shipDisplayIcon.gameObject.SetActive(true);
                        }
                    }
                }
                catch (Exception)
                {
                }
            }
            else
            {
                if (icon.shipDisplayIcon != null)
                {
                    icon.shipDisplayIcon.color = EnemyColor(tm);
                    icon.shipDisplayIcon.transform.rotation = Quaternion.Euler(0f, 180f, v.transform.eulerAngles.y);
                    if (!icon.shipDisplayIcon.gameObject.activeSelf)
                    {
                        icon.shipDisplayIcon.gameObject.SetActive(true);
                    }
                }
                if (icon.contactText != null)
                {
                    icon.contactText.color = EnemyColor(tm);
                }
            }
            return true;
        }

        private static bool UpdateAir(TacticalMap tm, Contact c)
        {
            Transform tr;
            float yaw;
            if (c.kind == Kind.Heli)
            {
                if (c.heli == null || c.heli.durability <= 0f || !c.heli.gameObject.activeInHierarchy)
                {
                    return false;
                }
                tr = c.heli.helibody != null ? c.heli.helibody : c.heli.transform;
                yaw = tr.eulerAngles.y;
            }
            else
            {
                if (c.aircraft == null || c.aircraft.durability <= 0f || !c.aircraft.gameObject.activeInHierarchy)
                {
                    return false;
                }
                tr = c.aircraft.transform;
                yaw = tr.eulerAngles.y;
            }
            if (c.icon.shipDisplayIcon != null)
            {
                c.icon.shipDisplayIcon.color = EnemyAirColor(tm);
            }
            PlaceIcon(tm, c.icon, tr.position, yaw, true);
            return true;
        }

        private static bool UpdateMissile(TacticalMap tm, Contact c)
        {
            if (!IsAlive(c))
            {
                return false;
            }
            Transform tr = null;
            if (c.torpedo != null)
            {
                tr = c.torpedo.transform;
            }
            else if (c.epicWeapon != null)
            {
                tr = c.epicWeapon.transform;
            }
            if (tr == null)
            {
                return false;
            }
            Vector3 p = tr.position;
            if (p.y < 995f)
            {
                // 已落海/入水
                return false;
            }
            PlaceIcon(tm, c.icon, p, tr.eulerAngles.y, true);
            UpdateMissileTrail(tm, c, p);
            return true;
        }

        private static void UpdateMissileTrail(TacticalMap tm, Contact c, Vector3 worldPos)
        {
            if (c.icon == null || tm.positionMarkerTorpedo_enemy == null || tm.torpedoLayer == null)
            {
                return;
            }
            c.trailTimer += Time.deltaTime;
            if (c.trailTimer >= 0.25f)
            {
                c.trailTimer = 0f;
                int maxTail = tm.numberOfMovesInTail > 0 ? tm.numberOfMovesInTail : 8;
                while (c.trail.Count >= maxTail)
                {
                    Transform old = c.trail[0];
                    c.trail.RemoveAt(0);
                    DestroyPooledObject(old != null ? old.gameObject : null);
                }
                try
                {
                    GameObject go = ObjectPoolManager.CreatePooled(tm.positionMarkerTorpedo_enemy, c.icon.transform.position, Quaternion.Euler(45f, 90f, -90f));
                    if (go != null)
                    {
                        Transform mark = go.transform;
                        mark.SetParent(tm.torpedoLayer.transform, false);
                        mark.localPosition = c.icon.transform.localPosition;
                        c.trail.Add(mark);
                    }
                }
                catch (Exception)
                {
                }
            }
            float ps = tm.positionSize * tm.orthFactor;
            for (int i = 0; i < c.trail.Count; i++)
            {
                if (c.trail[i] != null)
                {
                    c.trail[i].localScale = new Vector3(ps, ps, ps);
                }
            }
        }
    }
}
