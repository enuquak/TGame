# 从制作台到实服副本

浏览器在本机制作台创建模板 `qamireguard`（雾沼卫士，13 HP），将 FirstDungeon 的两波各设为一只，并把角色一级攻击设为 4。剧情 `reed_warden_falls` 的首领出生点为 `reed-warden`，末击显示自定义台词，下一步播放聚光。四个分区均保存后重新载入核对。[保存回读](evidence/live-game/author.json) · [波次制作台](evidence/live-game/author-waves.png)

游戏使用制作台所保存的整套 YAML 启动正式服务。两位角色经各自的 Gate 主连接和场景连接进入同一训练副本。每波只出现一只新模板怪，四次有效命中使生命变为 9、5、1、0。两端各收到一次死亡事件；分别重发两波的原始末击，第一波仍只出现一个次波目标，第二波保持通关。[服务端回执与双端观测](evidence/live-game/play.json) · [受击](evidence/live-game/play-final-strike-hit.png) · [死亡](evidence/live-game/play-final-death.png)

末波归零后出现编辑器写入的台词“雾沼守卫倒下，石门前的灯亮了。”玩家确认后进入聚光步骤，退出登录再选同一角色仍停在聚光。跳过剧情并再次登录，剧情保持结束。[通关台词](evidence/live-game/play-clear-story.png) · [重登续演](evidence/live-game/play-resumed-spotlight.png)

本次双人验收使用共享训练副本。独立挑战的准入和断线保留另由 `--private-challenges` 对应的短测及独立模式实服记录覆盖。
