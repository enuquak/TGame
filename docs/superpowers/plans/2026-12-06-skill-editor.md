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

## SKED02　编辑并核对源文件差异

依赖 SKED01。两个编辑器共用引用下拉、校验结果和逐步预览面板。引用从 `server.yaml` 的 include 建索引，选项显示 ID、名称和出处；技能预览的目标限选对应场景的 Monster。修改数值后，在临时副本通过原入口加载完整候选配置，错误定位到源字段。引擎的 `ServerConfiguration` 始终只读。

离线工具按原文节点生成局部补丁，保留未知字段、注释及顺序；无法无损修改时保留草稿并提示。显示可评审的统一 diff，确认保存时独占写入并复核打开时的文件指纹，冲突则展示磁盘差异供重新应用。评审样例为把攻击距离 2 改为 3，仅产生一处 diff；另一窗口先改过文件时，原稿与磁盘版本均可取回。
