# 技能编辑器提案 · SKED01–SKED03

首个可评审样例是玩家用普通近战击杀 MainWorld 的苔角兽。策划能看到每个数值的来源，修改草稿，并从 Scene 的逐击回执判断手感变化。拟在 `tools/` 下提供离线编辑入口。

## SKED01　给现有近战建立稳定 ID

前置为现有 `scene.yaml` 和 `SceneCombat.cs`。先在工具中将普通近战映射为一个定义，建议固定 ID 为 `basic_melee`。列表按 ID 引用，显示名可改。原型的三个可编辑字段各有唯一来源。

| 字段 | 现有 YAML 路径 | 样例值 |
| --- | --- | --- |
| 距离 | `sceneSpace.attackRange` | 2 格，按曼哈顿距离 |
| 两次攻击的最短间隔 | `sceneSpace.attackIntervalMilliseconds` | 600 毫秒 |
| 一级基础攻击力 | `levels[1].baseAttack` | 4 |

评审时选中 `MainWorld/mossling`，面板应另列场景参数 `sceneSpace.monsterMaxHp = 12`。TAB01/TAB02 接入后从角色等级表读取普攻伤害；旧配置缺少等级表时沿用 `sceneSpace.attackDamage`。技能面板展示来源并可跳到等级表对应行。当前配置没有技能表；未来支持第二个技能时，再由开发者设计 `skills.yaml`、入口 include 和 Scene 按 ID 取定义的迁移，一次切换数值来源。
