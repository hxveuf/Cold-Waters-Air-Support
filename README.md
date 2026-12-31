# Cold Waters · 空中支援模组（Air Support）

仅玩家可用的战术地图空中支援插件：召唤固定翼编队执行**对舰空袭 / 对潜攻击**，使用**电子侦察卫星**侦察指定区域，并把支援机发现的目标通过数据链同步到战术地图。

适用于 Cold Waters + Epic Mod + BepInEx（5.4.23）。

## 安装

1. 前置：BepInEx 与 Epic Mod。
2. 将 `bin/AirSupport.dll` 复制到 `Cold Waters/BepInEx/plugins/AirSupport.dll`。
3. 启动游戏，自动生成配置 `BepInEx/config/com.yuyu.coldwaters.airsupport.cfg`。

## 使用

打开**战术地图**，左下角面板：

- **三颗按钮**：`对舰空袭`、`对潜攻击`、`侦察卫星`。状态与倒计时显示在按钮上。
- **机型配置**：展开后按「对舰空袭机型 / 对潜攻击机型」列出，显示**机型、巡航速度、可用武装**；点击卡片即切换该任务的出击机型，选择将跨关卡保留。
- **选点**：点按钮后，左键点**第 1 点（出生点）**，再点**第 2 点（最终航点）**；移动鼠标时有实时方向箭头。右键或关战术地图取消。
- **重标航点**：架次执行中再次点击按钮，可在地图上重新选择最终航点，途中的飞机会立即改道，盘旋中的飞机将飞往新点。

## 功能概览

- **编队出击**：默认 4 架菱形编队（`FormationSize` 可改），途中可索敌并开火。
- **弹药分配**：目标数 ≤ 4 时每架攻击一个目标；> 4 时每目标保底 4 枚后均分；单一水面舰只派一架攻击，其余僚机返航；单一潜艇将从四周集中攻击。
- **对舰**：以机型雷达探测目标，导弹进入索敌距离时开火。
- **对潜**：在设定半径内搜索潜艇，从四周切入投掷反潜鱼雷。
- **离场**：弹药耗尽、巡航超时后离场。
- **生存自卫**：飞机将自动规避来袭导弹，使用热焰弹，机载空空导弹拦截敌机与敌导弹。
- **数据链**：支援机发现的敌舰、敌机、敌导弹实时显示在战术地图（含导弹轨迹）。
- **电子侦察卫星**：半径 80 km，在地图上选中心点，5 秒后标记所有海面舰艇、飞机及导弹，持续 10 分钟。

## 配置

配置文件：`BepInEx/config/com.yuyu.coldwaters.airsupport.cfg`

| 分组              | 键                                                          | 默认                | 说明                     |
| --------------- | ---------------------------------------------------------- | ----------------- | ---------------------- |
| General         | Enabled / VerboseLog                                       | true              | 总开关 / 日志开关             |
| Strike          | ShipAircraft / SubAircraft                                 | usn_f18 / usn_p3c | 默认对舰 / 对潜机型            |
| Timing          | CooldownSeconds                                            | 30                | 召唤冷却（秒）                |
| Timing          | SearchTimeSeconds                                          | 20                | 盘旋等待时间（秒）              |
| Timing          | MaxLifetimeSeconds                                         | 30                | 巡逻超时时间（秒）              |
| Timing          | EgressClimbPitchDeg / EgressClimbAltitude                  | 80 / 1400         | 离场爬升角（度）/ 脱离高度         |
| Attack          | ShipSearchRadiusYards                                      | 0                 | 对舰探测半径（码，0=机型雷达距离）     |
| Attack          | SubSearchRadiusYards                                       | 15000             | 对潜搜索半径（码）              |
| Attack          | LaunchRangeYards                                           | 0                 | 对舰开火距离（码，0=导弹索敌距离的95%） |
| Attack          | TorpedoDropRadiusUnits                                     | 5                 | 投雷触发距离                 |
| Flight          | SpeedFactor                                                | 1.0               | 飞行速度倍率                 |
| Flight          | TurnRateDegPerSec                                          | 40                | 转向速率（度/秒）              |
| Flight          | MaxBankDeg / RollRateDegPerSec                             | 62 / 150          | 转弯最大坡度（度）/ 滚转速率        |
| Flight          | PitchRateDegPerSec / MaxPitchDeg                           | 32 / 26           | 俯仰速率 / 常规最大俯仰角         |
| Flight          | AircraftDurability                                         | 100               | 支援机耐久                  |
| Formation       | FormationSize / FormationSpacingUnits                      | 4 / 8             | 编队数量 / 间距              |
| Defense         | SamGuidanceEnabled                                         | true              | 接管敌防空导弹对空指导            |
| Defense         | SamTurnRateScale / SamHitRadiusUnits                       | 3.0 / 0.5         | 敌导弹转向倍率 / 近炸半径         |
| Evasion         | EvadeEnabled / EvadeTriggerDistanceUnits                   | true / 160        | 规避开关 / 触发距离            |
| Countermeasures | FlareEnabled / FlareCharges                                | true / 24         | 热焰弹开关 / 每架总发数          |
| Countermeasures | FlareBurstSize / FlareDecoyChance                          | 3 / 0.45          | 热焰弹齐射数量 / 单发诱骗概率       |
| AirToAir        | AamEnabled / AamRangeYards                                 | true / 0          | 机载空空导弹自动拦截（0=自动射程）     |
| AirToAir        | AamTurnRateDegPerSec / AamLifetimeSeconds                  | 90 / 8            | 空空导弹转向速率 / 最长飞行时间      |
| Satellite       | SatelliteEnabled                                           | true              | 电子侦察卫星开关               |
| Satellite       | SatelliteRadiusKm                                          | 80                | 侦察半径（km）               |
| Satellite       | SatelliteActivationDelaySeconds / SatelliteDurationSeconds | 5 / 600           | 侦查延迟 / 持续时间（秒）         |
| Satellite       | SatelliteCooldownSeconds                                   | 0                 | 结束后冷却（秒）               |

其余细分参数见配置文件内注释或 `README_FULL.md`。

## 构建

```bash
cd ColdWatersAirSupport
dotnet build -c Release
```

## 许可

[MIT License](LICENSE)
