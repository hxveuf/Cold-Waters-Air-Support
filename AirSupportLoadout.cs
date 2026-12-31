using System;
using System.Collections.Generic;
using System.Text;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 一种可选的空袭机型配置：机型 + 该任务使用的机载武器 + 该武器备弹，附带整机挂载列表（用于菜单显示「飞机型号 / 可用武装」）。
    /// </summary>
    internal class AirSupportOption
    {
        internal int aircraftID;
        internal string prefabName;
        internal string displayName;   // 机型显示名（aircraftName，缺失时用 prefabName）
        internal string shortName;     // 折叠开关上用的短名（displayName 首个词，如 F/A-18）
        internal float cruiseSpeed;    // 巡航速度（aircraft.txt 的 CruiseSpeed，节）
        internal string speedText;     // 菜单显示的速度文字（如 "1160 节"）
        internal SupportMission mission;
        internal int weaponID;         // 本任务使用的武器（对舰=HomeSettings 含 SHIP 的导弹；对潜=TORPEDO）
        internal int ammo;             // 该武器单机备弹
        internal string weaponName;    // 本任务主武器名
        internal string weaponsLine;   // 菜单第二行：整机可用武装（主武器高亮）
    }

    /// <summary>
    /// 空袭机型配置表：从 databaseaircraftdata / databaseweapondata 自动枚举所有固定翼机型及其挂载，
    /// 按任务拆成「对舰空袭」「对潜攻击」两类可选配置；玩家在可折叠菜单里选择，选择跨关卡保留。
    /// </summary>
    internal static class AirSupportLoadout
    {
        internal static readonly List<AirSupportOption> Options = new List<AirSupportOption>();
        internal static int Version;

        private static int selectedShip = -1;
        private static int selectedSub = -1;
        private static Database builtDb;

        internal static void EnsureBuilt(Database db)
        {
            if (db == null || db.databaseaircraftdata == null || db.databaseweapondata == null)
            {
                return;
            }
            if (builtDb == db && Version > 0 && Options.Count > 0)
            {
                return;
            }
            Build(db);
        }

        private static string SelectedPrefab(SupportMission m)
        {
            AirSupportOption o = GetSelected(m);
            return o != null ? o.prefabName : null;
        }

        private static void Build(Database db)
        {
            string keepShip = SelectedPrefab(SupportMission.ShipStrike);
            string keepSub = SelectedPrefab(SupportMission.SubStrike);
            Options.Clear();

            DatabaseAircraftData[] acs = db.databaseaircraftdata;
            DatabaseWeaponData[] ws = db.databaseweapondata;
            List<AirSupportOption> shipOpts = new List<AirSupportOption>();
            List<AirSupportOption> subOpts = new List<AirSupportOption>();
            for (int a = 0; a < acs.Length; a++)
            {
                DatabaseAircraftData d = acs[a];
                if (d == null || d.aircraftType != "FIXED WING")
                {
                    continue;
                }
                if (d.torpedoIDs == null || d.torpedoIDs.Length == 0)
                {
                    continue;
                }
                int shipIdx = -1;
                int subIdx = -1;
                for (int i = 0; i < d.torpedoIDs.Length; i++)
                {
                    int wid = d.torpedoIDs[i];
                    if (wid < 0 || wid >= ws.Length)
                    {
                        continue;
                    }
                    DatabaseWeaponData w = ws[wid];
                    if (w == null)
                    {
                        continue;
                    }
                    if (shipIdx < 0 && w.homeSettings != null && Array.IndexOf(w.homeSettings, "SHIP") >= 0)
                    {
                        shipIdx = i;
                    }
                    if (subIdx < 0 && string.Equals(w.weaponType, "TORPEDO", StringComparison.OrdinalIgnoreCase))
                    {
                        subIdx = i;
                    }
                }
                if (shipIdx >= 0)
                {
                    AddOption(db, a, d, SupportMission.ShipStrike, shipIdx, shipOpts);
                }
                if (subIdx >= 0)
                {
                    AddOption(db, a, d, SupportMission.SubStrike, subIdx, subOpts);
                }
            }
            // 分区输出：先全部对舰空袭机型，再全部对潜攻击机型（避免按数据库顺序交错混排）
            Options.AddRange(shipOpts);
            Options.AddRange(subOpts);

            selectedShip = FindIndex(SupportMission.ShipStrike, keepShip ?? AirSupportPlugin.ShipAircraftName);
            selectedSub = FindIndex(SupportMission.SubStrike, keepSub ?? AirSupportPlugin.SubAircraftName);
            builtDb = db;
            Version++;

            int ns = 0;
            int nu = 0;
            for (int i = 0; i < Options.Count; i++)
            {
                if (Options[i].mission == SupportMission.ShipStrike) ns++;
                else nu++;
            }
            AirSupportOption s = GetSelected(SupportMission.ShipStrike);
            AirSupportOption u = GetSelected(SupportMission.SubStrike);
            AirSupportPlugin.Trace("loadout table built: shipOptions=" + ns + " subOptions=" + nu +
                                   " selectedShip=" + (s != null ? s.prefabName + "/" + s.weaponName + "x" + s.ammo : "none") +
                                   " selectedSub=" + (u != null ? u.prefabName + "/" + u.weaponName + "x" + u.ammo : "none"));
        }

        private static void AddOption(Database db, int aircraftID, DatabaseAircraftData d, SupportMission m, int idx, List<AirSupportOption> into)
        {
            int wid = d.torpedoIDs[idx];
            DatabaseWeaponData w = db.databaseweapondata[wid];
            if (w == null)
            {
                return;
            }
            int n = d.torpedoNumbers != null && idx < d.torpedoNumbers.Length ? d.torpedoNumbers[idx] : 1;
            if (n <= 0)
            {
                return;
            }
            AirSupportOption o = new AirSupportOption();
            o.aircraftID = aircraftID;
            o.prefabName = d.aircraftPrefabName;
            o.displayName = string.IsNullOrEmpty(d.aircraftName) ? d.aircraftPrefabName : d.aircraftName.Trim();
            o.shortName = ShortName(o.displayName);
            o.cruiseSpeed = d.cruiseSpeed;
            o.speedText = ((int)Math.Round(d.cruiseSpeed)) + " 节";
            o.mission = m;
            o.weaponID = wid;
            o.ammo = n;
            o.weaponName = string.IsNullOrEmpty(w.weaponName) ? w.weaponPrefabName : w.weaponName.Trim();
            o.weaponsLine = BuildWeaponsLine(db, d, wid);
            into.Add(o);
        }

        // 短名：取机型显示名第一个词（F/A-18 Super Hornet → F/A-18），过短则用全名
        private static string ShortName(string full)
        {
            if (string.IsNullOrEmpty(full))
            {
                return "-";
            }
            int sp = full.IndexOf(' ');
            if (sp >= 3)
            {
                return full.Substring(0, sp);
            }
            return full;
        }

        // 整机挂载列表：主武器高亮（金色），其余可用武装灰蓝
        private static string BuildWeaponsLine(Database db, DatabaseAircraftData d, int primaryWid)
        {
            StringBuilder sb = new StringBuilder();
            DatabaseWeaponData[] ws = db.databaseweapondata;
            for (int i = 0; i < d.torpedoIDs.Length; i++)
            {
                int wid = d.torpedoIDs[i];
                if (wid < 0 || wid >= ws.Length)
                {
                    continue;
                }
                DatabaseWeaponData w = ws[wid];
                if (w == null || w.isDecoy || w.isSonobuoy)
                {
                    continue;
                }
                int n = d.torpedoNumbers != null && i < d.torpedoNumbers.Length ? d.torpedoNumbers[i] : 1;
                if (n <= 0)
                {
                    continue;
                }
                string nm = string.IsNullOrEmpty(w.weaponName) ? w.weaponPrefabName : w.weaponName.Trim();
                string part = nm + "×" + n;
                if (sb.Length > 0)
                {
                    sb.Append(" · ");
                }
                if (wid == primaryWid)
                {
                    sb.Append("<color=#ffd27a>").Append(part).Append("</color>");
                }
                else
                {
                    sb.Append("<color=#9fb6c8>").Append(part).Append("</color>");
                }
            }
            return sb.ToString();
        }

        // 优先匹配指定机型（保留上次选择或 cfg 默认）；找不到则取该任务第一项
        private static int FindIndex(SupportMission m, string prefab)
        {
            int first = -1;
            for (int i = 0; i < Options.Count; i++)
            {
                AirSupportOption o = Options[i];
                if (o.mission != m)
                {
                    continue;
                }
                if (first < 0)
                {
                    first = i;
                }
                if (!string.IsNullOrEmpty(prefab) && string.Equals(o.prefabName, prefab, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return first;
        }

        internal static AirSupportOption GetSelected(SupportMission m)
        {
            int idx = m == SupportMission.ShipStrike ? selectedShip : selectedSub;
            if (idx < 0 || idx >= Options.Count)
            {
                return null;
            }
            AirSupportOption o = Options[idx];
            return o != null && o.mission == m ? o : null;
        }

        internal static bool Select(AirSupportOption o)
        {
            if (o == null)
            {
                return false;
            }
            int idx = Options.IndexOf(o);
            if (idx < 0)
            {
                return false;
            }
            bool changed;
            if (o.mission == SupportMission.ShipStrike)
            {
                changed = selectedShip != idx;
                selectedShip = idx;
            }
            else
            {
                changed = selectedSub != idx;
                selectedSub = idx;
            }
            return changed;
        }
    }
}
