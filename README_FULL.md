# Cold Waters · 空中支援（Air Support）插件

仅玩家可用的战术地图「空中支援」：三颗按钮（对舰空袭 / 对潜攻击 / 电子侦察卫星），按钮上方有可折叠的「机型配置」菜单用于选择空袭机型（显示飞机型号与可用武装）；两点选点确定入场方向与航点后固定翼从地图外飞入，完成攻击后离场。支援机发现的目标通过数据链同步显示到玩家战术地图；还可召唤电子侦察卫星对指定区域做持续侦察。面板不再显示文字说明/提示行，状态只体现在按钮文案上。
工程：`AirSupport.csproj`（net35，引用游戏 Managed 下的 Assembly-CSharp / UnityEngine / UnityEngine.UI 与 BepInEx 5.4.23）。产物 `bin/AirSupport.dll` 已部署到 `BepInEx/plugins/AirSupport.dll`。

## 当前版本（v0.1）已实现

- 专用面板只在**全屏战术地图**打开时显示（关卡内 `AddFields.levelLoaded` + 全屏地图 `background.activeSelf`）：位于左下角原生「敌我信息框」正上方，**左边与宽度动态对齐原生信息框**（`GetInfoBoxMetrics` 从 `ownShipData` 向上找带背景图的信息框容器，取 left/top/width，宽度换算成画布单位后限制在 240~330；测不到时回退 267），收起时高 90（三颗并排按钮 42 高 + 一行 28 高折叠开关），尺寸跟随 HUD 缩放；主菜单、HUD 小地图都不显示也不接受选点。面板不再有文字说明行，状态/倒计时只显示在按钮文案上（`·选点…`、`·重标…`、`冷却 Ns`、`卫星 mm:ss` 等）。
- **可折叠「机型配置」菜单**（位于三颗按钮正上方，`[Strike]` 的 `ShipAircraft` / `SubAircraft` 只作为默认选中项）：
  - 收起时一行开关显示当前选择：`▶ 机型配置  对舰:F/A-18  对潜:P-3C`（机型短名）；点击展开（`▼ 机型配置（点击收起）`），面板向上加高列出配置表。
  - 展开后为**不受左下信息框宽度限制的独立宽菜单**（宽 470 画布单位，屏幕不够宽时自动收缩；卡片高 44，可用屏幕高度不足时可压到 36，带独立半透明底板）：**单列大卡片**，卡片按任务分区连续排列（先全部对舰、再全部对潜，不按数据库顺序交错）：两个分区「对舰空袭机型」（挂载 `HomeSettings` 含 `SHIP` 导弹的固定翼：F/A-18 Super Hornet / Forger-A / Flanker-D）与「对潜攻击机型」（挂载 `TORPEDO` 的固定翼：P-3A / P-3C / Shackleton MR2 / BE-12 / IL-38 / TU-142 / Y-8X / J-8 等）。
  - 每张卡片第一行：左侧**飞机型号**（`aircraftName`，14px）+ 右侧**巡航速度**（`CruiseSpeed` 节，13px 青色，如 `1160 节`）；第二行：该机**可用武装**（`TorpedoTypes`/`TorpedoNumbers` 全部挂载：武器名×数量，12px，本任务将使用的主武器金色高亮，其余灰蓝）；配置表在进入关卡时由 `aircraft.txt`/`weapons.txt` 自动生成，不写死机型。
  - 点击卡片即把该机型（连同对应任务武器与单机备弹）设为该任务的出击配置，当前选中卡片标 `●` 并高亮绿色；对舰、对潜各自独立选择，选择跨关卡保留。之后召唤的飞机即按所选机型/武器/备弹出击（`aircraft init ... weapon=... ammo=...`、`sortie launched ... aircraft=...`）。
  - 日志：`loadout table built: shipOptions=.. subOptions=.. selectedShip=... selectedSub=...`、`loadout menu rows built: rows=.. cols=..`、`loadout menu expanded/collapsed`、`loadout selected: <任务> aircraft=... weapon=...xN changed=True/False`。
- 每类独立冷却 30 秒（按钮上显示 `冷却 Ns`）；冷却中按钮置灰；同类同时只允许 1 批在空中（该批执行中按钮仍可点，见「重标最终航点」）。
- 点击按钮进入**两点选点**（仅在全屏战术地图，右键或关闭地图取消）：
  - 第 1 点 = **飞机出生点/方向起点**，第 2 点 = 最终航点；**入场方向 = 第 1 点 → 第 2 点的直线方向**，编队以第 1 点为中心、朝第 2 点方向展开出生（不再按入场距离回退到地图外）。两点几乎重合时方向回退为「玩家 → 航点」，出生点仍为第 1 点。
  - 点完第 1 点后、移动鼠标选第 2 点期间，战术地图上会实时画一支从第 1 点指向鼠标的箭头（`PickArrow`，两端带小方块），动态提示飞机入场方向；它用 `tacmapscroller` 平面逆变换把世界坐标转回屏幕像素，随地图缩放/平移保持一致。
- **电子侦察卫星**（按钮「电子侦察卫星」，配置节 `[Satellite]`）：
  - 点击按钮后进入「卫星·选点…」状态（右键/关图取消），在战术地图上左键选一个中心点；地图立即显示以该点为中心、半径 `SatelliteRadiusKm`（默认 **80 km** ≈ 87,489 码 ≈ 1165 世界单位）的细边覆盖圆环（512px 贴图、描边仅约 1.4px≈直径 0.27% 并带抗锯齿，内部淡填充；等待过境期间黄色闪烁）。
  - **过境延迟 `SatelliteActivationDelaySeconds`（默认 5 秒）**：倒计时结束后卫星开始出图（按钮变 `卫星 mm:ss` 倒计时、圆环变青色），日志 `satellite launched` → `satellite online ...`。
  - 覆盖期间持续扫描圆内并实时绘制到战术地图：**所有海面舰艇**（不含潜艇/生物/钻井平台；**强制最高解析度**：舰级名 + 舰种剪影 + 敌方颜色，且当原生传感器只给出低解析度"发现"接触时卫星高解析度图标仍保持显示，仅原生已识别/分类后才让位）、**敌直升机 / 敌固定翼飞机**（橙色空中图标 + 实时朝向）、**敌方导弹**（原生 `Torpedo` 反舰导弹 + `EpicModWeapon` 含防空导弹；位置、朝向与轨迹点）。目标离开 80 km 半径、被摧毁或落海即从卫星图层移除；新进入半径的目标会被补画。
  - **持续时间 `SatelliteDurationSeconds`（默认 600 秒 = 10 分钟）**：期间按钮不可再次召唤（同一时间只允许 1 颗卫星）；到期后卫星接触自动移除（日志 `satellite finished`、`datalink: satellite ended removed=.. keptByLink=..`），若某接触同时被支援机雷达/数据链发现则保留为数据链接触。之后按钮恢复可用（`SatelliteCooldownSeconds` 默认 0，可配额外冷却）。
  - 日志：`satellite placement started`、`satellite pick: center=...`、`satellite launched: center=... radius=80km ... delay=5s duration=600s`、`satellite online ... contacts ships=.. air=.. missiles=..`、`datalink: satellite ship contact ... (forced max resolution)`、`datalink: satellite air/missile contact ...`、`satellite finished: duration elapsed`。
  - 顺带修正数据链敌方颜色：之前误用 `navyColors[2]`（NeutralColor 绿色），现改为 `navyColors[1]`（EnemyColor），与原生敌方接触同色。
  - 落点严格等于鼠标位置（`MaxCallRangeUnits` 默认 0 = 不限制）。选点时对图标容器 `tacmapscroller` 平面做屏幕射线求交再 `InverseTransformPoint`，与图标/标记的 `localPosition = wp * zoomFactor` 互逆，并保留原生 `waypointMarker` 链做对照日志；地图上留下随缩放变大的落点标记。
- **执行中重标最终航点（航点可变动）**：某一类架次执行中，它的按钮文案变为 `对舰空袭·重标` / `对潜攻击·重标` 且可点击：点一下进入重标模式（`重标…`），此时地图上从**当前航点**画一支实时指向鼠标的箭头（提示改道后的新飞行方向）并标出当前航点与鼠标点；**左键单击地图**即把最终航点改到该处，**右键取消**，关闭战术地图也会取消。
  - 改航点后架次 `StrikePoint`、地图上的航点标记同步移动；仍在 `Ingress` 途中的飞机立刻转向飞往新航点；原本已在旧航点盘旋（`OnStation`）的飞机重新进入 `Ingress` 飞往新航点，到达后再次盘旋（巡逻超时 `MaxLifetimeSeconds` 从到达新航点重新计时）；已进入 `Egress` 垂直爬升离场的飞机不再回头。
  - 日志：`retarget re-pick started`、`retarget pick: ... new wp=...`、`sortie waypoint moved: ... retargeted=n/m`、`retarget waypoint: usn_f18 slot=n phase=... old=... new=...`（在旧航点盘旋的记 `on-station -> ingress`）、`waypoint retargeted: ...`。
- 固定翼（默认对舰 `usn_f18`，对潜 `usn_p3c`）**出生在第 1 个选点**（编队各机按 `formationOffset` 排在四周），保持 1006 高度朝第 2 点（航点）飞行，带战术地图飞机图标；图标尺寸、文字缩放/位置、朝向每帧按 `iconSize * orthFactor` 与原生飞机一致刷新，随地图缩放变化。
- 支援机挂载一个禁用状态的 `EpicModPlayerAircraft` 代理并登记到 `PlayerAircraft`（`IsAirborne=true`、`State="AircraftFollow"`、`Durability=AircraftDurability`）：原生 **F4（Camera To Aircraft）** 可选中支援机视角；销毁/回收时若镜头正跟随则交还玩家潜艇。
- 由于代理在 `ActivePlayerAircraft` 中，敌方舰艇的防空导弹（`Enemy_AntiAirMissile` → `EpicModSurfaceToAirMissile`）会自动拦截支援机。原版对支援机几乎打不中（先飞向发射瞬间的过期位置、60° 鼻锥外就丢锁、rim-156a 转弯半径 48 单位 > 支援机盘旋半径 30 单位、50Hz 点判定 0.146 单位会被 0.34 单位/步穿过），因此 mod 用 Harmony 接管了「目标是支援机」的导弹制导：直接锁定实时位置、提前量追踪、转向速率 ×`SamTurnRateScale`、线段扫掠近炸判定 `SamHitRadiusUnits`；命中后 `Durability<=0`，架次记为 `shot down`。日志会输出 `sam launched` / `sam lock` / `sam hit`。（`SamGuidanceEnabled=false` 即恢复原版行为。）
- **编队出击 + 途中攻击 + 弹药分摊**：每次召唤默认 `FormationSize=4` 架（长机 + 左右僚机 + 尾机菱形，间距 `FormationSpacingUnits`），每架自带机型原始弹药；编队飞向打击点的**途中（Ingress）即可索敌并开火**（对舰进入开火距离就在途中发射，对潜途中发现潜艇会转向目标投雷），不必先到航点。编队内所有目标与弹药由 `AirSupportSortie` 统一分配，每 0.4 秒按目标列表/在场飞机变化重算：
  - 目标数 **<= 4**：每架飞机攻击一个目标（飞机多于目标时按 slot 轮流分到各目标，例如 2 个目标 4 架 → 每目标 2 架；飞机少于目标时兜底拆给多目标）；
  - 目标数 **> 4**：每个目标先保底 **4 枚**，剩余导弹再平均分给各目标（除不尽时靠前目标多 1 枚）；每架飞机按订单顺序依次打（可在途中/盘旋中切换目标）；
  - 只有 **1 个目标**：
    - 对**舰**：只派**一架**飞机攻击（选剩余弹药的第一架），该机攻击完（弹药打光）即爬升撤离；其余僚机标记 stand-down：**还在飞往航点途中的继续飞往航点，到达航点后直接撤离；已经到达航点在盘旋的立刻直接撤离**。同一目标不会被重新分给第二架。
    - 对**潜**：**集中攻击**——编队内所有可用飞机全部打这艘潜艇，不设 stand-down；各机按 `slot * 360° / N` 分到不同方位（4 架即 0°/90°/180°/270°），先飞到潜艇四周各自的进入点再沿径向切入投雷，每架投完自己的 2 枚鱼雷后各自爬升离场。
  - 各机按自己的份额消耗弹药，份额打完/弹药打光即各自垂直爬升离场，互不等待；全部飞机结束架次才释放 UI 与地图标记。`FormationSize=1` 即单机。
- **姿态机动飞行**（偏航 / 俯仰 / 滚转三者耦合，`[Flight] MaxBankDeg` 等）：飞机不再保持同一高度水平平移，而是按真实姿态沿机头方向前进——
  - 航向偏差小时只做轻微**偏航偏转**；偏差大（≥30°）时先**压坡度（滚转）用机翼转弯**，坡度越深转弯越快（最大坡度 `MaxBankDeg`，默认 62°，滚转速率 `RollRateDegPerSec` 默认 150°/s），转大弯时额外**拉杆抬头**（纵向机动，最多 +8°）；
  - 纵向按高度差抬头爬升 / 低头俯冲调节（俯仰速率 `PitchRateDegPerSec` 默认 32°/s，常规最大俯仰 `MaxPitchDeg` 默认 26°），机动最低高度 940，不会俯冲入海；
  - 离场仍是压平机翼后拉起至 `EgressClimbPitchDeg` 近垂直爬升。导弹/鱼雷投放点高度仍固定 1000，不受机体俯仰影响。
- **被击落表现**：代理 `Durability` 归零（被敌防空导弹命中，日志 `sam hit ...`）不再瞬间消失——转入残骸坠落：挂接原生 `shootDownEffect` 拖烟、尾旋翻滚、抛物线坠海（约 3 秒），落水时**按原生直升机/战机坠海（`BoomAir` / `AircraftDestroyed`）的落水效果**生成 `surfacePlumes[0]`：根粒子 `startSize=0`、随机偏航 120~240°、50s 后回收，9 个子粒子按原生参数逐项配置（水柱/水雾/浪花/涟漪的 `startSize`、`playbackSpeed`、`startLifetime`、`startDelay`、`maxParticleSize`、`localScale`、`localPosition`），并生成海面油污 `oilSlicks[1]`（`GameDataManager.smokeAngle` 朝向）；残骸烟迹脱钩后保留 60s 自然消散，随后回收（日志 `shot down ... -> wreck falling`、`wreck splash fx ... plume children=9 oilSlick=True smokeReleased=True`、`wreck splashed ...`、`despawn ... shot down (wreck splashed)`）；残骸不再参与目标/规避/发射，并立即注销代理与地图图标。
- **规避机动**（`EvadeEnabled`）：探测到来袭防空导弹进入 `EvadeTriggerDistanceUnits` 时，飞机不再沿航线飞，改为朝威胁侧方（beam 方向）压满坡度（最大 78°）按 `TurnRateDegPerSec × EvadeTurnRateScale` 急转，并每 `EvadeIntervalSeconds` 左右换向做 S 形蛇行，**换向同时交替爬升/俯冲 ±40 单位（纵向机动）**；脱离威胁后约 0.8s 恢复航线并回到巡航高度。规避期间对舰/对潜武器仍可投放（不中断攻击）。
- **热焰弹**（`FlareEnabled`）：来袭导弹进入 `FlareReleaseRangeUnits` 时自动齐射 `FlareBurstSize` 发（有向后下方抛洒、发光的视觉热焰弹），每发按 `FlareDecoyChance` 掷骰子诱骗一枚来袭导弹；被诱骗的导弹会转去追热焰弹并在诱饵点自毁（`sam spoofed` / `sam decoyed expire`），不再伤害飞机。每架 `FlareCharges` 发、`FlareCooldownSeconds` 间隔。
- 离场改为**接近垂直高飞**：弹药打光、到点 `SearchTimeSeconds` 内找不到目标、或巡逻超时（`MaxLifetimeSeconds`，**从到达航点开始巡逻 OnStation 起计时**，默认 30 秒；入场途中不计时）→ 各机以 `EgressClimbPitchDeg`（默认 80°）向上爬升，升到 `EgressClimbAltitude`（默认 1400）即视为脱离战场并回收（图标、标记、代理一并清掉），日志记 `climbed out at y=...`。
- 目标搜索**以每架仍在任务中的飞机当前位置为圆心、按该机自己的雷达/搜索半径实时探测**（Ingress 途中与到点盘旋共用同一份 `enemyvesselsonlevel` 目标列表）：**雷达一搜索到目标就立即纳入本架次目标池并预分配**（日志 `radar contact: <目标> by slot=n dist=..yd radar=..yd -> pre-assigned`），此后目标即使飞出雷达范围也保持分配，直到沉没/失效；新目标出现时按下面规则重算分摊。
  - 对潜：找 `shipType == "SUBMARINE"` 的敌艇（以飞机当前位置为圆心、`SubSearchRadiusYards` 为半径探测，扫到即预分配），按分配方位从潜艇四周接近，在 `TorpedoDropRadiusUnits`（默认 **5** 世界单位，大于 3.33 的转弯半径）内投掷机载反潜鱼雷（`torpedoIDs` 第 0 格，按玩家机 `DropWeapon` 同款字段初始化：`whichNavy=0`、`isAirborne/airDropped=true`、`usesParachute=true`、`interceptMode=""` 走通用声自导；初始航点设为投雷点，落水即激活搜索，不再飞向世界原点）。
  - 对舰：**探测半径 = 机型雷达距离**（`ShipSearchRadiusYards` 默认 0 = 用机型雷达 `aircraft.txt` 的 `RADAR=` → `sensors.txt` 的 `RADARRange`，如 `usn_f18` 的 `usn_aps-115` = 370400 码；>0 为手动上限，不会超过雷达距离）；雷达在飞机出生（第 1 个选点）时就能发现范围内敌舰并立即预分配目标，该半径只用于探测/统计目标数、做编队分摊。**开火距离**另算：默认 = 机载导弹**索敌距离**（`weapons.txt` 的 `SensorRange`）的 **95% 向下取整**（`usn_agm-88` SensorRange=30000 码 → `attackRange = 28500` 码；`LaunchRangeYards` > 0 时用手动值），进入该距离后按 0.7s 间隔齐射机载反舰导弹（默认 AGM-88，`interceptMode` 按 `HomeSettings=SHIP` 设置，其余字段照搬玩家机 `DropWeapon`）。发射瞬间导弹**朝目标方向定向**，并把 `initialWaypointPosition` 设为发射瞬间的目标位置（原生空射导弹飞向该初始航点，之前未赋值会默认飞向世界原点导致坠海）。日志含 `headingErr=..deg`、`seekerRange=30000yd attackRange=28500yd`。
  - **逐弹指定目标**：原版 `Torpedo.CheckTargetInSensorCone()` 在 `interceptMode=SHIP` 时根本不看发射时瞄的是谁，而是按舰队优先级（航母 → 巡洋舰 → 其它 → aquiredByASM 最少）或传感器锥内列表第一个选目标，导致多目标时所有导弹飞近后全部改追同一艘舰。现由 `AirSupportTorpedoPatches`（Harmony Prefix）在发射时登记「这枚导弹 → 分配给它的那艘舰」，每帧选目标时强制 `targetTransform` 为该舰（`cruiseYValue = max(1000.06, 舰y+0.04)`），**并调用原版 `CheckWithinSensorAngles(target)` 让 `torpedoGuidance` 朝目标做提前量/俯仰引导**（跳过原函数时必须补上这一步，否则导弹保持发射瞬间朝下 22° 的俯仰角、几秒内坠海自爆），目标沉没/不存在才释放登记交回原版；日志 `missile homing: usn_agm-88 -> <舰名> dist=..yd`。
- **机载空空导弹**（`[AirToAir] AamEnabled`，默认开）：自动读取机型 `TorpedoTypes/TorpedoNumbers` 中的空空导弹——`usn_f18` 携带 `usn_agm-88` ×8 + `usn_aim-9` ×2（`HomeSettings=MISSILE` 识别为可对空/反导），`usn_p3c` 只有鱼雷没有空空弹。携带空空弹的飞机在 `Ingress/OnStation` 阶段自动搜索射程（默认取武器 `SensorRange` 与最大射程较小值，`usn_aim-9` = 30000 码 ≈ 399 单位）内目标：**优先拦截敌方导弹**（`sensormanager.torpedoObjects` 中 `whichNavy != 0` 的导弹），其次**攻击敌方空中单位**（`combatai.enemyAircraft` / `enemyHelicopters`，优选取前方最近）。每架飞机按挂载数消耗（F/A-18 共 2 发），`AamFireIntervalSeconds` 间隔；**每个敌方单位同时只分配 1 发**（全局 `Engaged` 表按目标实例占位，目标被摧毁/导弹失效后释放）。空空导弹由 `AirSupportAam` 自控飞行（`airtoair` 参数：速度取武器实际速度 ≈161 单位/秒、`AamTurnRateDegPerSec` 追踪、提前量、线段扫掠近炸 `AamFuzeRadiusScale × AntiAirInterceptionRadius`），命中概率沿用武器数据（`AntiAircraftHitProbability` 0.9 / `AntiMissileHitProbability` 0.6）：命中敌机 → 原生 `BoomAir` + `durability=0` + 隐藏地图图标；命中敌方导弹 → `ShootMissileDown(true)`。日志：`aircraft init ... aam=usn_aim-9x2 aamRange=30000yd`、`aam launched usn_aim-9 from ... -> enemy aircraft/missile ...`、`aam shot`、`aam homing/hit/missed/intercept/expired`。
- **数据链**：`AirSupportDatalink` 把支援机雷达/搜索发现的目标实时同步到玩家战术地图（只做地图显示，不修改原生传感器/TMA 判定），三类目标全部持续跟踪、随地图缩放刷新、切关自动清理。**去重**：当玩家自己的声呐/雷达已探测或识别出某艘舰（`sensormanager.detectedByPlayer/identifiedByPlayer` 为真，原生蓝色接触已显示）时，该舰的数据链图标自动隐藏，原生接触丢失后再自动恢复显示，不会出现两套图标/舰名重叠：
  - **敌水面舰艇 / 潜艇**：用原生舰艇接触模板 `tm.shipContact`（红色、舰种剪影、舰级名；之前误用鱼雷小图标模板导致图上几乎看不到）；来源为架次扫描上报 + 任一在场支援机雷达实时探测；目标沉没后换成沉没图标并保留；接触建立后即使目标离开雷达也持续更新位置。
  - **敌直升机 / 敌固定翼飞机**：任一在场支援机雷达覆盖到即建立接触，橙色空中图标（`TacticalMapIcon.mapHelicopterIcon / mapAircraftIcon`，同原生空情图标样式），每帧跟随 `helibody` / 飞机位置与朝向；`durability<=0` 或销毁即移除。
  - **敌导弹（飞行中）**：同时枚举原生 `sensormanager.torpedoObjects` 中 `isMissile && whichNavy!=0` 的导弹，以及 `EpicModWeapon.Weapons` 中 `WhichNavy!=0` 的导弹（含敌方舰艇防空导弹 `EpicModSurfaceToAirMissile`）；每帧更新位置与朝向（SAM 用黄色 `icon_sam.png`，反舰导弹用 `icon_missile.png` 敌方弹色），并每 0.25s 在 `tm.torpedoLayer` 上打一个 `positionMarkerTorpedo_enemy` 轨迹点（最多 `numberOfMovesInTail` 个），能看到整条飞行轨迹；被击落/命中/落水/自毁即移除。
  - 日志：`datalink: new contact ...`、`datalink: new air contact helicopter/aircraft ... detected by slot=.. radar=..yd`、`datalink: new missile contact <弹名> (SAM/missile) detected by slot=.. radar=..yd`、`datalink: icon created <kind> <label> sprite=... iconSize=...`。
- 弹药打光/分配份额打完、到点后 `SearchTimeSeconds` 内找不到目标、或巡逻超时（`MaxLifetimeSeconds`，到航点起算）→ 接近垂直爬升离场（见上）。
- 所有关键事件输出到 BepInEx 日志（前缀 `Air Support:`）。

## 尚未实现（下一阶段）

- **完善敌对空导弹攻击**（你选的是「敌方防空 + 空空都要」）：
  1. ~~敌方舰艇防空导弹~~（已通过代理接入，并用 `AirSupportSamPatches` 接管对支援机的制导，见上）：命中击落逻辑已生效，可选做爆炸特效与 `PlayerMessage` 提示。
  2. 敌方空空导弹（截击机尚未实现）：让敌方截击机（或敌方 AI 战机）把 `interceptMode` 设为 `AIRCRAFT` / `airDropped=true` / `whichNavy=1`，并让机载空空弹能锁定我方支援机；等同阶段一并处理前一轮审查发现的「AI 战机空射导弹不走对空寻的」缺陷。

## 配置（BepInEx 配置项，位于 `BepInEx/config/com.yuyu.coldwaters.airsupport.cfg`）

| 分组 | 键 | 默认 | 说明 |
|---|---|---|---|
| General | Enabled | true | 总开关 |
| General | VerboseLog | true | 打印事件日志 |
| Strike | ShipAircraft | usn_f18 | 对舰机型（aircraft.txt 的 AircraftObjectReference） |
| Strike | SubAircraft | usn_p3c | 对潜机型 |
| Timing | CooldownSeconds | 30 | 每类冷却（秒），按钮显示剩余秒数 |
| Timing | EntryDistanceUnits | 800 | 已废弃：出生点固定为第 1 个选点，仅当未提供第 1 点时兜底回退 |
| Timing | EgressClimbPitchDeg | 80 | 离场爬升仰角（度，45~89） |
| Timing | EgressClimbAltitude | 1400 | 爬升到该高度（世界单位 y）视为脱离战场 |
| Timing | SearchTimeSeconds | 20 | 到点无目标时盘旋等待时间 |
| Timing | MaxLifetimeSeconds | 30 | 巡逻超时（秒）：到达航点开始巡逻起计时，超时高飞离场 |
| Attack | ShipSearchRadiusYards | 0 | 对舰雷达探测半径（码）：0=联动机型雷达 `RADARRange`（无雷达回退 20000），>0 手动收窄；以在场飞机位置为圆心探测，雷达发现即预分配目标 |
| Attack | SubSearchRadiusYards | 15000 | 对潜搜索半径（码） |
| Attack | LaunchRangeYards | 0 | 对舰开火距离（码）：0=自动取导弹索敌距离 `SensorRange` 的 95% 向下取整（AGM-88→28500），>0 手动 |
| Attack | TorpedoDropRadiusUnits | 5 | 对潜投雷触发距离（世界单位；需大于转弯半径 3.33） |
| Flight | SpeedFactor | 1.0 | 飞行速度倍率 |
| Flight | TurnRateDegPerSec | 40 | 转向速率（度/秒） |
| Flight | MaxBankDeg | 62 | 转弯最大滚转坡度（度），小偏角只轻微偏转、大偏角压坡度用机翼转弯 |
| Flight | RollRateDegPerSec | 150 | 滚转（压坡度/回平）速率（度/秒） |
| Flight | PitchRateDegPerSec | 32 | 俯仰（抬头/低头）速率（度/秒） |
| Flight | MaxPitchDeg | 26 | 常规飞行最大俯仰角（度） |
| Flight | MaxCallRangeUnits | 0 | 打击点距玩家上限（0=不限制，落点严格等于鼠标点） |
| Flight | AircraftDurability | 100 | 支援机耐久（敌方防空导弹命中判定击落） |
| Defense | SamGuidanceEnabled | true | 接管敌防空导弹对支援机的制导（false=原版） |
| Defense | SamTurnRateScale | 3.0 | 敌防空导弹追击支援机的转向速率倍率 |
| Defense | SamHitRadiusUnits | 0.5 | 敌防空导弹对支援机的近炸判定半径（世界单位，≈34 m） |
| Formation | FormationSize | 4 | 每次出击飞机数量（1=单机，4=菱形编队） |
| Formation | FormationSpacingUnits | 8 | 编队间距（世界单位） |
| Evasion | EvadeEnabled | true | 来袭导弹逼近时做规避急转 |
| Evasion | EvadeTriggerDistanceUnits | 160 | 触发规避的导弹距离（世界单位） |
| Evasion | EvadeTurnRateScale | 2.2 | 规避转向速率倍率（×TurnRateDegPerSec） |
| Evasion | EvadeIntervalSeconds | 2.0 | 规避时左右换向间隔（S 形） |
| Countermeasures | FlareEnabled | true | 自动释放热焰弹 |
| Countermeasures | FlareCharges | 24 | 每架热焰弹总发数 |
| Countermeasures | FlareBurstSize | 3 | 每次齐射发数 |
| Countermeasures | FlareCooldownSeconds | 2.5 | 齐射间隔（秒） |
| Countermeasures | FlareReleaseRangeUnits | 150 | 导弹进入该距离自动释放热焰弹 |
| Countermeasures | FlareDecoyChance | 0.45 | 每发热焰弹诱骗一枚导弹的概率 |
| AirToAir | AamEnabled | true | 自动使用机载空空导弹攻击敌空中单位 / 拦截敌导弹（每单位 1 发） |
| AirToAir | AamRangeYards | 0 | 空空导弹交战距离（码）：0=自动取 `SensorRange` 与最大射程较小值（AIM-9→30000） |
| AirToAir | AamTurnRateDegPerSec | 90 | 空空导弹追踪转向速率（度/秒） |
| AirToAir | AamSpeedFactor | 1.0 | 空空导弹速度倍率 |
| AirToAir | AamFireIntervalSeconds | 1.5 | 同一架飞机两次发射最小间隔（秒） |
| AirToAir | AamFuzeRadiusScale | 1.5 | 近炸半径倍率（× `AntiAirInterceptionRadius`） |
| AirToAir | AamLifetimeSeconds | 8 | 空空导弹最长飞行时间（秒） |
| Satellite | SatelliteEnabled | true | 启用电子侦察卫星按钮与功能 |
| Satellite | SatelliteRadiusKm | 80 | 侦察半径（公里） |
| Satellite | SatelliteActivationDelaySeconds | 5 | 选点后过境出图延迟（秒） |
| Satellite | SatelliteDurationSeconds | 600 | 覆盖持续时间（秒，默认 10 分钟） |
| Satellite | SatelliteCooldownSeconds | 0 | 覆盖结束后再次调用冷却（秒） |

## 测试检查表

1. 进游戏（先开配置里 `VerboseLog=true`），打开战术地图：左下出现面板（对舰空袭 / 对潜攻击 / 侦察卫星 三颗按钮 + 上方「▶ 机型配置」开关），面板内无说明文字；日志 `panel layout: ... infoW=..px via=<信息框容器名> -> panel left=.. w=..` 确认面板左边与宽度对齐左下信息框。
2. 点「▶ 机型配置」展开列表：日志 `loadout table built ...`、`loadout menu rows built: rows=12 ...`、`loadout menu expanded`；单列大卡片分「对舰空袭机型 / 对潜攻击机型」两段，每张卡片显示飞机型号 + 速度（节）+ 可用武装，当前项带 `●`；点选另一机型（如对潜改选 P-3A / TU-142）→ `loadout selected: ... changed=True`，开关文案更新，再点开关收起（`loadout menu collapsed`）。
3. 点「对潜攻击」→ 左键选两点（第 1 点=出生点+方向起点，第 2 点=航点）→日志出现 `placement started`、`sortie launched`、`aircraft init`、`on station` 等；飞机从远处入场；地图出现航点标记与飞机图标。
4. 若点击的打击点 15000 码内有敌潜艇：日志 `plan rN: single submarine target=... concentrated attack: aircraft=4/4 ...`，各机 `orders ... bearing=0/90/180/270deg`，从四周切入后 `torpedo dropped usn_mk46_84 slot=n ... bearing=...deg dist=...`（两枚），随后各自 `egress`、`despawn`。切关/打开全屏战术地图可看到 `datalink: new contact ...` 对应的红色目标接触图标。
5. 「对舰空袭」同理：日志 `aircraft init ... seekerRange=30000yd attackRange=28500yd ... aam=usn_aim-9x2 aamRange=30000yd`；`sortie launched ... entry=<第1点> ...` 确认飞机出生在第 1 个选点；随即出现 `radar contact: <目标> by slot=0 dist=..yd radar=..yd -> pre-assigned`（出生即雷达发现并预分配，早于进入开火距离）；多目标时各机 `orders` 分到不同舰，每枚 `missile launched ... target=<分配的舰>` 后出现 `missile homing: usn_agm-88 -> <同一舰>`，应分别命中各自目标而不再全部扑向同一艘；战术地图同步出现数据链目标图标。
6. 冷却期间按钮显示 `冷却 Ns`，30 秒后恢复可用。
7. 取消：点击按钮后右键或关闭地图，应回到待命状态。
8. 离场：日志 `egress ... climbAlt=1400 pitch=80`，飞机接近垂直爬升，到 1400 后 `despawn ...: climbed out at y=...`。
9. 敌舰防空：日志依次出现 `sam launched: usn_rim-156a from ...`、`sam lock: ... -> usn_f18 dist=...yd`；接近时出现 `evade start ...`、`flares ... spoofed=x/y`、`sam spoofed: ...`，命中时 `sam hit: ... slot=n ...` → `despawn usn_f18 slot=n: shot down`。
10. 编队：一次召唤出现 4 条 `aircraft init ... slot=0/4 ... slot=3/4` 与 `sortie launched ... count=4/4`；各机 `egress ... slot=n` 与 `despawn ... slot=n: climbed out` 独立出现。
11. 重标航点：架次执行中点同类按钮（显示 `·重标`）→ 出现 `retarget re-pick started`，鼠标移动时箭头随动；左键点在别处 → `retarget pick`、`sortie waypoint moved ... retargeted=4/4`、每架飞机 `retarget waypoint ... old=... new=...`（盘旋中的记 `on-station -> ingress`），地图标记移到新点，飞机掉头飞向新航点，到达后出现新的 `on station ... at <新航点>`。
12. 电子侦察卫星：点「电子侦察卫星」→ 左键选中心点 → 日志 `satellite launched ... radius=80km ... delay=5s duration=600s`，地图出现黄色闪烁覆盖圆环（80 km）；5 秒后 `satellite online ... contacts ships=.. air=.. missiles=..`，圆环变青色，圆内海面舰艇（蓝色舰级名+舰种剪影）、敌机（橙色）、敌导弹（带轨迹）全部实时显示；约 600 秒后 `satellite finished: duration elapsed` 与 `datalink: satellite ended removed=..`，卫星接触从地图消失。
13. 空空导弹：有敌方空中单位/导弹进入 AIM-9 射程时出现 `aam launched usn_aim-9 from usn_f18 slot=n -> enemy aircraft/enemy missile ... aamLeft=1`，随后 `aam shot` 与 `aam hit: ... destroyed enemy aircraft ...` 或 `aam intercept: ... shot down enemy missile ...`；同一目标在飞弹未消失前不会被第二架重复分配。

## 构建

```
cd ColdWatersAirSupport
dotnet build -v q
copy bin\AirSupport.dll "E:\SteamLibrary\steamapps\common\Cold Waters\BepInEx\plugins\"
```
