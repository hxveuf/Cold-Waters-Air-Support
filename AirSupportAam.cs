using System;
using System.Collections.Generic;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 支援机挂载的格斗弹（如 usn_f18 的 usn_aim-9）自动化：
    ///  - 沿飞行途中自动搜索机载空空导弹射程内的敌方空中单位（combatai.enemyAircraft / enemyHelicopters）与敌方导弹
    ///    （sensormanager.torpedoObjects 中 whichNavy != 0 的导弹），优先拦截来袭导弹，其次攻击敌机；
    ///  - 每个敌方单位只分配 1 发（全局 Engaged 表按目标实例登记，导弹在飞期间其它飞机不会重复打同一目标）；
    ///  - 每架飞机只消耗自己机型配置的空空导弹数量（F/A-18 = AIM-9 ×2，P-3C 无空空弹不参与）；
    ///  - 自控飞行（提前量追踪 + 每帧转向 + 线段近炸判定），命中判定与效果沿用原生数据：
    ///      对敌机：antiAircraftHitProbability，命中后原生 BoomAir 效果 + durability=0 + 隐藏地图图标；
    ///      对敌导弹：antiMissileHitProbability，命中后调用 Torpedo.ShootMissileDown(true)。
    /// </summary>
    internal class AirSupportAam : MonoBehaviour
    {
        // 已被某发在飞空空导弹锁定的目标（GameObject 实例 ID → 导弹）
        private static readonly Dictionary<int, AirSupportAam> Engaged = new Dictionary<int, AirSupportAam>();

        private int kind; // 0 = 空中单位（Aircraft / Helicopter），1 = 敌方导弹（Torpedo）
        private GameObject targetGo;
        private Aircraft targetAircraft;
        private Helicopter targetHelicopter;
        private Torpedo targetMissile;
        private string targetLabel;
        private string weaponName;
        private int targetId;

        private float speed;
        private float turnRate;
        private float fuzeRadius;
        private float hitProb;
        private float life;
        private float maxTravel;
        private float age;
        private Vector3 launchPos;

        private Vector3 lastTargetPos;
        private Vector3 targetVel;
        private bool hasLast;

        private Transform visual;
        private Material bodyMat;
        private TrailRenderer trail;
        private Material trailMat;

        // ======================= 目标搜索与发射 =======================

        // 为 owner 找最近的可打目标并发射 1 发；成功返回目标描述，否则 null
        internal static string TryLaunch(AirSupportAircraft owner, DatabaseWeaponData w, float rangeUnits)
        {
            if (owner == null || w == null)
            {
                return null;
            }
            Vector3 pos = owner.transform.position;
            Vector3 fwd = owner.transform.forward;
            int kind;
            GameObject go;
            string label;
            string desc;
            if (!FindTarget(pos, fwd, rangeUnits, out kind, out go, out label, out desc))
            {
                return null;
            }
            if (go == null || Engaged.ContainsKey(go.GetInstanceID()))
            {
                return null;
            }
            AirSupportAam aam = Spawn(owner, w, go, kind, label, rangeUnits);
            if (aam == null)
            {
                return null;
            }
            return desc;
        }

        private static bool FindTarget(Vector3 pos, Vector3 fwd, float rangeUnits, out int kind, out GameObject go, out string label, out string desc)
        {
            kind = 0;
            go = null;
            label = null;
            desc = null;
            float best = rangeUnits;
            GameObject bestGo = null;
            string bestLabel = null;
            string bestDesc = null;

            // 1) 优先拦截来袭导弹（最近、且在射程内）
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                Torpedo[] torps = uf != null && uf.playerfunctions != null && uf.playerfunctions.sensormanager != null
                    ? uf.playerfunctions.sensormanager.torpedoObjects
                    : null;
                if (torps != null)
                {
                    for (int i = 0; i < torps.Length; i++)
                    {
                        Torpedo t = torps[i];
                        if (t == null || t.databaseweapondata == null || !t.databaseweapondata.isMissile || t.whichNavy == 0)
                        {
                            continue;
                        }
                        if (t.shotDown || t.destroyMe || t.hasSplashed || !t.gameObject.activeInHierarchy)
                        {
                            continue;
                        }
                        if (Engaged.ContainsKey(t.gameObject.GetInstanceID()))
                        {
                            continue;
                        }
                        float d = Vector3.Distance(pos, t.transform.position);
                        if (d > best || d >= best)
                        {
                            continue;
                        }
                        if (d < best)
                        {
                            best = d;
                            bestGo = t.gameObject;
                            bestLabel = t.databaseweapondata.weaponPrefabName;
                            bestDesc = "enemy missile " + bestLabel + " dist=" + d.ToString("F1") + "u";
                        }
                    }
                    if (bestGo != null)
                    {
                        kind = 1;
                        go = bestGo;
                        label = bestLabel;
                        desc = bestDesc;
                        return true;
                    }
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aam scan missile error: " + e.Message);
            }

            // 2) 敌方空中单位：优选取前方半球内最近的，其次任意方向最近的
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                CombatAI cai = uf != null ? uf.combatai : null;
                if (cai == null)
                {
                    return false;
                }
                float bestFront = rangeUnits;
                float bestAny = rangeUnits;
                GameObject frontGo = null, anyGo = null;
                string frontLabel = null, anyLabel = null;
                string frontDesc = null, anyDesc = null;
                if (cai.enemyAircraft != null)
                {
                    for (int i = 0; i < cai.enemyAircraft.Length; i++)
                    {
                        Aircraft a = cai.enemyAircraft[i];
                        if (a == null || a.durability <= 0f || !a.gameObject.activeInHierarchy)
                        {
                            continue;
                        }
                        EvaluateAirTarget(pos, fwd, a.gameObject, rangeUnits, ref bestFront, ref bestAny, ref frontGo, ref anyGo, ref frontLabel, ref anyLabel, ref frontDesc, ref anyDesc);
                    }
                }
                if (cai.enemyHelicopters != null)
                {
                    for (int i = 0; i < cai.enemyHelicopters.Length; i++)
                    {
                        Helicopter h = cai.enemyHelicopters[i];
                        if (h == null || h.durability <= 0f || !h.gameObject.activeInHierarchy)
                        {
                            continue;
                        }
                        EvaluateAirTarget(pos, fwd, h.gameObject, rangeUnits, ref bestFront, ref bestAny, ref frontGo, ref anyGo, ref frontLabel, ref anyLabel, ref frontDesc, ref anyDesc);
                    }
                }
                if (frontGo != null)
                {
                    kind = 0;
                    go = frontGo;
                    label = frontLabel;
                    desc = frontDesc;
                    return true;
                }
                if (anyGo != null)
                {
                    kind = 0;
                    go = anyGo;
                    label = anyLabel;
                    desc = anyDesc;
                    return true;
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aam scan aircraft error: " + e.Message);
            }
            return false;
        }

        private static void EvaluateAirTarget(Vector3 pos, Vector3 fwd, GameObject go, float rangeUnits,
            ref float bestFront, ref float bestAny, ref GameObject frontGo, ref GameObject anyGo,
            ref string frontLabel, ref string anyLabel, ref string frontDesc, ref string anyDesc)
        {
            if (go == null || Engaged.ContainsKey(go.GetInstanceID()))
            {
                return;
            }
            Vector3 tp = go.transform.position;
            float d = Vector3.Distance(pos, tp);
            if (d > rangeUnits)
            {
                return;
            }
            string name = GetTargetName(go);
            Vector3 to = tp - pos;
            to.y = 0f;
            bool inFront = to.sqrMagnitude < 0.01f || Vector3.Dot(to.normalized, fwd) > 0.1f;
            if (inFront && d < bestFront)
            {
                bestFront = d;
                frontGo = go;
                frontLabel = name;
                frontDesc = "enemy aircraft " + name + " dist=" + d.ToString("F1") + "u";
            }
            if (d < bestAny)
            {
                bestAny = d;
                anyGo = go;
                anyLabel = name;
                anyDesc = "enemy aircraft " + name + " dist=" + d.ToString("F1") + "u";
            }
        }

        private static string GetTargetName(GameObject go)
        {
            try
            {
                Aircraft a = go.GetComponent<Aircraft>();
                if (a != null && a.databaseaircraftdata != null)
                {
                    return !string.IsNullOrEmpty(a.databaseaircraftdata.aircraftName) ? a.databaseaircraftdata.aircraftName : a.databaseaircraftdata.aircraftPrefabName;
                }
                Helicopter h = go.GetComponent<Helicopter>();
                if (h != null && h.databaseaircraftdata != null)
                {
                    return !string.IsNullOrEmpty(h.databaseaircraftdata.aircraftName) ? h.databaseaircraftdata.aircraftName : h.databaseaircraftdata.aircraftPrefabName;
                }
                Torpedo t = go.GetComponent<Torpedo>();
                if (t != null && t.databaseweapondata != null)
                {
                    return t.databaseweapondata.weaponPrefabName;
                }
            }
            catch (Exception)
            {
            }
            return go.name;
        }

        private static AirSupportAam Spawn(AirSupportAircraft owner, DatabaseWeaponData w, GameObject targetGo, int kind, string label, float rangeUnits)
        {
            try
            {
                Vector3 launchPos = owner.transform.position;
                Vector3 aim = targetGo.transform.position;
                Vector3 dir = aim - launchPos;
                if (dir.sqrMagnitude < 0.0001f)
                {
                    dir = owner.transform.forward;
                }
                if (dir.sqrMagnitude < 0.0001f)
                {
                    dir = Vector3.forward;
                }
                dir.Normalize();

                GameObject go = new GameObject("AirSupportAam_" + w.weaponPrefabName);
                go.transform.position = launchPos + dir * 0.6f;
                go.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
                AirSupportAam aam = go.AddComponent<AirSupportAam>();
                aam.Init(owner, w, targetGo, kind, label, rangeUnits, go.transform.position);
                AirSupportPlugin.Trace("aam shot: " + w.weaponPrefabName + " from " + owner.DisplayName + " slot=" + owner.SlotIndex +
                                       " -> " + (kind == 1 ? "enemy missile " : "enemy aircraft ") + label +
                                       " dist=" + Vector3.Distance(launchPos, aim).ToString("F1") + "u");
                return aam;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aam spawn failed: " + e);
                return null;
            }
        }

        // ======================= 初始化 / 视觉 =======================

        private void Init(AirSupportAircraft owner, DatabaseWeaponData w, GameObject targetGo, int kind, string label, float rangeUnits, Vector3 spawnPos)
        {
            this.kind = kind;
            this.targetGo = targetGo;
            this.targetLabel = label;
            this.weaponName = w != null ? w.weaponPrefabName : "aam";
            this.targetAircraft = targetGo.GetComponent<Aircraft>();
            this.targetHelicopter = targetGo.GetComponent<Helicopter>();
            this.targetMissile = targetGo.GetComponent<Torpedo>();
            this.launchPos = spawnPos;
            this.targetId = targetGo.GetInstanceID();
            Engaged[targetId] = this;

            float sp = w != null ? w.actualActiveRunSpeed : 120f;
            if (sp < 40f)
            {
                sp = Mathf.Max(40f, (w != null ? w.activeRunSpeed : 1600f) / 10f);
            }
            this.speed = Mathf.Clamp(sp * Mathf.Max(0.2f, AirSupportPlugin.AamSpeedFactor), 40f, 600f);
            this.turnRate = Mathf.Max(20f, AirSupportPlugin.AamTurnRateDegPerSec);
            float fuse = w != null ? w.antiAirInterceptionRadius : 0.64f;
            if (fuse < 0.2f)
            {
                fuse = 0.64f;
            }
            this.fuzeRadius = Mathf.Max(0.5f, fuse * Mathf.Max(1f, AirSupportPlugin.AamFuzeRadiusScale));
            float prob = 0.9f;
            if (w != null)
            {
                prob = kind == 0 ? w.antiAircraftHitProbability : w.antiMissileHitProbability;
            }
            this.hitProb = prob > 0f ? Mathf.Clamp01(prob) : (kind == 0 ? 0.9f : 0.6f);
            this.life = Mathf.Max(1f, AirSupportPlugin.AamLifetimeSeconds);
            this.maxTravel = Mathf.Max(rangeUnits * 1.25f, 50f);
            this.age = 0f;

            Vector3 to = targetGo.transform.position - spawnPos;
            if (to.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(to.normalized, Vector3.up);
            }
            lastTargetPos = targetGo.transform.position;
            hasLast = false;
            BuildVisual();
        }

        private void BuildVisual()
        {
            try
            {
                GameObject body = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                body.name = "AamBody";
                Collider c = body.GetComponent<Collider>();
                if (c != null)
                {
                    UnityEngine.Object.Destroy(c);
                }
                visual = body.transform;
                visual.SetParent(transform, false);
                visual.localPosition = Vector3.zero;
                visual.localRotation = Quaternion.identity;
                visual.localScale = new Vector3(0.10f, 0.10f, 0.48f);
                Renderer r = body.GetComponent<Renderer>();
                if (r != null)
                {
                    Shader sh = Shader.Find("Sprites/Default");
                    if (sh == null)
                    {
                        sh = Shader.Find("Unlit/Color");
                    }
                    if (sh == null)
                    {
                        sh = Shader.Find("Standard");
                    }
                    if (sh != null)
                    {
                        bodyMat = new Material(sh);
                        bodyMat.color = new Color(1f, 0.92f, 0.65f, 1f);
                        r.material = bodyMat;
                    }
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }

                trail = gameObject.AddComponent<TrailRenderer>();
                trail.time = 0.65f;
                trail.startWidth = 0.20f;
                trail.endWidth = 0.02f;
                trail.autodestruct = false;
                Shader tsh = Shader.Find("Sprites/Default");
                if (tsh == null)
                {
                    tsh = Shader.Find("Unlit/Color");
                }
                if (tsh != null)
                {
                    trailMat = new Material(tsh);
                    trailMat.color = new Color(1f, 0.78f, 0.42f, 0.85f);
                    trail.material = trailMat;
                }
                trail.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aam visual failed: " + e.Message);
            }
        }

        // ======================= 飞行与命中 =======================

        private void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f)
            {
                return;
            }
            age += dt;
            if (!TargetAlive())
            {
                Expire("target gone");
                return;
            }
            Vector3 tpos = targetGo.transform.position;
            Vector3 prevTargetPos = hasLast ? lastTargetPos : tpos;
            if (!hasLast)
            {
                hasLast = true;
                lastTargetPos = tpos;
                targetVel = Vector3.zero;
            }
            else
            {
                Vector3 instVel = (tpos - lastTargetPos) / dt;
                if (instVel.magnitude > 400f)
                {
                    instVel = Vector3.zero;
                }
                targetVel = Vector3.Lerp(targetVel, instVel, 0.35f);
                lastTargetPos = tpos;
            }

            Vector3 pos = transform.position;
            Vector3 prevPos = pos;
            float dist = Vector3.Distance(pos, tpos);
            float leadT = Mathf.Clamp(dist / Mathf.Max(1f, speed), 0f, 3f);
            Vector3 aim = tpos + targetVel * leadT;
            Vector3 to = aim - pos;
            if (to.sqrMagnitude > 0.000001f)
            {
                Quaternion want = Quaternion.LookRotation(to.normalized, Vector3.up);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, want, turnRate * dt);
            }
            Vector3 newPos = pos + transform.forward * speed * dt;
            transform.position = newPos;

            // 线段扫掠近炸：本帧导弹位移段 vs 本帧目标位移段的最小距离
            float md = SegmentSegmentDistance(prevPos, newPos, prevTargetPos, tpos);
            if (md <= fuzeRadius)
            {
                Fuse();
                return;
            }
            if (age > life || Vector3.Distance(newPos, launchPos) > maxTravel)
            {
                Expire("out of range/lifetime");
            }
        }

        private bool TargetAlive()
        {
            if (targetGo == null || !targetGo.activeInHierarchy)
            {
                return false;
            }
            if (kind == 0)
            {
                if (targetAircraft != null)
                {
                    return targetAircraft != null && targetAircraft.durability > 0f;
                }
                if (targetHelicopter != null)
                {
                    return targetHelicopter != null && targetHelicopter.durability > 0f;
                }
                return false;
            }
            if (targetMissile == null)
            {
                return false;
            }
            return targetMissile != null && !targetMissile.shotDown && !targetMissile.destroyMe && !targetMissile.hasSplashed;
        }

        private void Fuse()
        {
            Vector3 p = transform.position;
            SpawnExplosion(p);
            bool hit = UnityEngine.Random.value < hitProb;
            if (hit)
            {
                ApplyHit();
            }
            else
            {
                AirSupportPlugin.Trace("aam missed: " + weaponName + " -> " + targetLabel + " (fuze roll failed)");
            }
            Finish();
        }

        private void ApplyHit()
        {
            try
            {
                if (kind == 0)
                {
                    if (targetAircraft != null)
                    {
                        if (targetAircraft.GetComponent<BoomAir>() == null)
                        {
                            targetAircraft.gameObject.AddComponent<BoomAir>();
                        }
                        targetAircraft.durability = 0f;
                        if (targetAircraft.tacMapAircraftIcon != null)
                        {
                            targetAircraft.tacMapAircraftIcon.gameObject.SetActive(false);
                        }
                    }
                    else if (targetHelicopter != null)
                    {
                        if (targetHelicopter.GetComponent<BoomAir>() == null)
                        {
                            targetHelicopter.gameObject.AddComponent<BoomAir>();
                        }
                        targetHelicopter.durability = 0f;
                        if (targetHelicopter.tacMapHelicopterIcon != null)
                        {
                            targetHelicopter.tacMapHelicopterIcon.gameObject.SetActive(false);
                        }
                    }
                    AirSupportPlugin.Trace("aam hit: " + weaponName + " destroyed enemy aircraft " + targetLabel);
                }
                else
                {
                    if (targetMissile != null)
                    {
                        targetMissile.ShootMissileDown(true);
                    }
                    AirSupportPlugin.Trace("aam intercept: " + weaponName + " shot down enemy missile " + targetLabel);
                }
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("aam apply hit error: " + e.Message);
            }
        }

        private void SpawnExplosion(Vector3 p)
        {
            try
            {
                UIFunctions uf = UIFunctions.globaluifunctions;
                if (uf != null && uf.database != null && uf.database.missileShotDown != null && uf.database.missileShotDown.Length > 0)
                {
                    GameObject fx = ObjectPoolManager.CreatePooled(uf.database.missileShotDown[UnityEngine.Random.Range(0, uf.database.missileShotDown.Length)], p, transform.rotation);
                    if (fx != null)
                    {
                        fx.SetActive(true);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private void Expire(string reason)
        {
            AirSupportPlugin.Trace("aam expired: " + weaponName + " -> " + targetLabel + " (" + reason + ") after " + age.ToString("F1") + "s");
            Finish();
        }

        private void Finish()
        {
            Release();
            UnityEngine.Object.Destroy(gameObject);
        }

        private void Release()
        {
            if (targetId != 0)
            {
                AirSupportAam cur;
                if (Engaged.TryGetValue(targetId, out cur) && cur == this)
                {
                    Engaged.Remove(targetId);
                }
                targetId = 0;
            }
        }

        private void OnDestroy()
        {
            Release();
            if (bodyMat != null)
            {
                Destroy(bodyMat);
                bodyMat = null;
            }
            if (trailMat != null)
            {
                Destroy(trailMat);
                trailMat = null;
            }
        }

        // 两条线段（a1→a2 与 b1→b2）的最小距离
        private static float SegmentSegmentDistance(Vector3 a1, Vector3 a2, Vector3 b1, Vector3 b2)
        {
            Vector3 da = a2 - a1;
            Vector3 db = b2 - b1;
            Vector3 r = a1 - b1;
            float aa = Vector3.Dot(da, da);
            float ee = Vector3.Dot(db, db);
            float f = Vector3.Dot(db, r);
            float s;
            float t;
            if (aa <= 1e-8f && ee <= 1e-8f)
            {
                return Vector3.Distance(a1, b1);
            }
            if (aa <= 1e-8f)
            {
                s = 0f;
                t = Mathf.Clamp01(f / ee);
            }
            else
            {
                float c = Vector3.Dot(da, r);
                if (ee <= 1e-8f)
                {
                    t = 0f;
                    s = Mathf.Clamp01(-c / aa);
                }
                else
                {
                    float b = Vector3.Dot(da, db);
                    float denom = aa * ee - b * b;
                    if (denom > 1e-8f)
                    {
                        s = Mathf.Clamp01((b * f - c * ee) / denom);
                    }
                    else
                    {
                        s = 0f;
                    }
                    t = (b * s + f) / ee;
                    if (t < 0f)
                    {
                        t = 0f;
                        s = Mathf.Clamp01(-c / aa);
                    }
                    else if (t > 1f)
                    {
                        t = 1f;
                        s = Mathf.Clamp01((b - c) / aa);
                    }
                }
            }
            Vector3 p = a1 + da * s;
            Vector3 q = b1 + db * t;
            return Vector3.Distance(p, q);
        }
    }
}
