# 守桥人的委托与双宿主演示

本批基于 `client-UIQ04`。完整可运行版本在 [client-AD06](https://github.com/enuquak/TGame/tree/client-AD06)。表中每个提案号打开一笔提交的差异，可按任务、战斗或分块分别评审。上一批的客户端、制作台与玩法见[游戏系统索引](2026-12-06-game-systems.md)。

## 从出生点开始

1. 注册并选角后，当前目标显示“去桥边与守桥人交谈”。出生时直接按 E 即可接委托。WASD 移动，地图上的目标标记会从守桥人转到银鳞鱼群。[出生画面](evidence/bridge-demo/welcome.png)
2. 采一条鱼后回到守桥人旁交鱼。他收下背包里的鱼后会指向暗泉入口。靠近入口时按 E，也可以点击地图上的入口。
3. 击败第一波的两只芦芽怪，第二波会出现芦泽守卫。预警圈锁定地面，走出圆圈能躲开重击。样例首领的预警为 1.5 秒，每次命中扣 50 点生命。倒地后选择“重试本波”可以从第二波重新交手。
4. 清场后回主世界找守桥人，点亮角色自己的桥灯。后续交谈和重登都会读取这个角色的进度。

## 双浏览器看归属

打开两个独立浏览器会话，各注册一个角色，进入同一主世界，勾选“显示分块”。本机演示配置使用两个 SceneSvr、五个常驻实体和一处容量为 1 的鱼群。技术演示可通过下面的 YAML 值复现，场景内容和账号数据使用各自的测试配置。

| 位置 | 演示值 |
| --- | --- |
| `process.yaml` 的 `processes.SceneSvr` | 2 |
| `scene.yaml` 的 `sceneSpace.worldPartitions` | `cellSize: 1`、`splitResidents: 7`、`mergeResidents: 6`、`maxBlocks: 2` |
| `MainWorld.spawns` | `shoal` 在 `(1, 3)`，`mossling` 在 `(-12, -3)`，其余使用提交中的坐标 |

实测中两个角色分别站在 `(-1, 3)` 和 `(0, 3)`。浏览器画面、场景快照和分块回执一致，分别显示块 2 的 `SceneSvr1 / epoch 1`、块 3 的 `SceneSvr2 / epoch 2`。两端同时采集同一个鱼群，一端收到 1 条鱼，另一端收到 `ResourceExhausted`。两人看到鱼群待补充，背包从 `0、0` 变成 `0、1`。离开 World 进入 Dungeon 后，分块图层自动关闭。[角色 A 的画面](evidence/bridge-demo/world-a.png) · [角色 B 的画面](evidence/bridge-demo/world-b.png)

## 逐项差异

| 提案 | 远端分支 | 评审重点 |
| --- | --- | --- |
| [AD01](https://github.com/enuquak/TGame/commit/802a99af7a178e7cb23b134b506372aa96b5d341) | `adventure-AD01` | 最后一波通关后向 Player 投递事件，按挑战身份去重，角色迁移时可重投。 |
| [AD02](https://github.com/enuquak/TGame/commit/49b38aaefe319bc10145f3c7ab04975fee8cda96) | `adventure-AD02` | 守桥人委托串联采鱼、扣包、通关与回城。旧委托进度可续接，点灯状态按角色保存。 |
| [AD03](https://github.com/enuquak/TGame/commit/78e510a1d5920d946eb9f684251cd1ed966f4f09) | `client-AD03` | 主线 HUD、当前波目标标记和角色桥灯。Scene 与 Base 回执先后到达时仍能刷新返程提示。 |
| [AD04](https://github.com/enuquak/TGame/commit/559dc4edf5d389b32b486494557cba49b2042127) | `client-AD04` | 场景 YAML 配置入口与出口，附近按 E 或用鼠标操作，文字输入时保留键盘输入。 |
| [AD05](https://github.com/enuquak/TGame/commit/8ad60499abe33efc7027d3db97cd9f741e18c8e3) | `studio-AD05` | 任务编辑器可以选择已编排的副本，预演通关条件和重复回执。 |
| [AD06](https://github.com/enuquak/TGame/commit/8d06a28bab71cb624fde9579a27816f634a85764) | `client-AD06` | 守桥人在出生点的交谈范围内。手动选中优先，其次按主线目标和距离选取。 |
| [DBG01](https://github.com/enuquak/TGame/commit/4c843f7b8d0f5fbc46fa850883af59dd71607d53) | `world-DBG01` | 已绑定的 World 场景连接可读取视野内的实际块边界、当前宿主和 epoch。 |
| [DBG02](https://github.com/enuquak/TGame/commit/3311e592f518485082c5740bff9aec2c7a6d474f) | `client-DBG02` | 客户端可开关分块图层、观察交接，进入副本时收起图层。 |
| [HM01](https://github.com/enuquak/TGame/commit/21890ba062d072608bc1cc73e31981604bc4e01e) | `combat-HM01` | 首领锁定地面落点，预警结束时按角色实际位置结算。 |
| [HM02](https://github.com/enuquak/TGame/commit/b487d1f05e39be05217d2c508e6a00219a5215d0) | `combat-HM02` | 个人挑战保存生命与重试令牌。重试保留之前的波次，只刷新当前波的实体。 |
| [HM03](https://github.com/enuquak/TGame/commit/87294721ff0fb56eeb81091b70e1ac5d7f8ab902) | `combat-HM03` | 客户端绘制预警圈、倒计时和生命，倒地后可直接重试本波。 |
| [HM04](https://github.com/enuquak/TGame/commit/a1a585004606c3fb6bd1d53e016cc365307180a7) | `studio-HM04` | 实体编辑器可添加或移除重击，调整预告、冷却、伤害与半径。挑战生命上限随场景配置加载。 |

## 验证记录

真实浏览器已从出生位置直接按 E 与守桥人交谈，核对 NPC 在可见范围内，并看到主线切换至采鱼目标。双浏览器跨块争鱼和进副本收起图层也已通过。编辑器对同一通关事件重放两次，计数保持为 1，第二个不同挑战使两次通关条件达标。

章节与首领专项分别覆盖交鱼写入失败后的重试、旧角色进度、点灯归属、躲避和命中、倒地重试与旧令牌。本轮记录中，完整章节的浏览器连贯通关和三位新玩家的独立试玩尚待验收。
