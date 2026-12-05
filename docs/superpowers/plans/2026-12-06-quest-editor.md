# 任务编辑器提案 · QED01–QED04

策划从任务列表选中稳定 ID，编辑名称和有序步骤，再用已确认事件重放一遍。首版使用 `quests.yaml` 已有的 `displayName` 和 `steps[{source, target, required}]`，每步匹配一种事件、一个目标和正整数次数。

## QED01　编辑两个已有任务

前置为 `server.yaml` 引入的 quests、items、scene 配置。打开 `gather_wood` 应显示「收集原木」和一行 Gather → wood × 2；打开 `meet_guide` 应依次显示 Talk → guide × 1、Gather → fish × 1。草稿支持增删、调序，列表直接展示结算顺序。

与技能工具共用引用下拉和校验面板。Gather 候选取自 `items.yaml` 的物品键，Talk 候选取自场景中 Npc 的 spawn key，显示名称和场景，保存原键。切换 source 后重新检查 target。评审时将 Gather 的目标改为 guide 或把次数改为 0，应定位到具体步骤；已有 Talk 目标若找不到 NPC，原加载器可回显原键，编辑器应保留原文并提示修正后再发布。

## QED02　预览权威事件与重放回执

依赖 QED01。共用逐步预览面板，由开发者接入隔离的 Player 和临时存档，调用 `PlayerQuests.cs` 的现有入口并读取任务快照。Talk 使用确认交谈的 NPC key 与事件 ID；Gather 必须已有该角色的入包回执，按结算 ID 取得实际物品。面板逐行列出事件、命中步骤和前后计数；条件仅使用现有 Gather、Talk，匹配与推进均交给运行时。

- `gather_wood`：重投同一笔 wood 结算后仍为 1/2，第二笔不同的 wood 结算才完成；缺少入包回执应报错。
- `meet_guide`：先收到 fish 无命中，再交谈 guide 进入第二步。按原 ID 重放那笔 fish 仍无命中，新 fish 结算才完成。运行时按角色保存 `source:eventId` 回执，连未命中也记录；同键换目标报冲突。

## QED03　以发布版为基准检查存档兼容

依赖 QED01。角色按任务 ID 保存 `StepIndex`、`Count`、`Completed`，回执还记录命中的步骤编号。对照上次发布的 YAML，只改显示名可放行；已发布 ID 的删除、改名及步骤增删、调序、换条件或改次数均拦截发布，草稿仍可预览。新玩法使用新任务 ID 并保留旧定义。未来需要原地升级时，再设计显式版本和进度迁移。

评审时交换 meet_guide 两步，差异应标出已交谈角色的第二步将被重新解释；追加步骤也要标出旧角色可能已保存完成标志。缺少发布基线时只允许保存草稿。
