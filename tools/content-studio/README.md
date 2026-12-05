# TGame 本机内容制作台

仓库根目录执行 `dotnet run --project tools/content-studio`，打开终端打印的本机地址。默认向上查找 `code/server/config/server.yaml`，页面侧栏显示实际路径。指定端口、复制到新的草稿目录可用以下命令。

```powershell
dotnet run --project tools/content-studio -- --config ./code/server/config/server.yaml --draft C:/Temp/tgame-draft --port 5188
```

发布后可在任意目录运行 `dotnet C:/studio/ContentStudio.dll --config C:/repo/code/server/config/server.yaml`。仅监听 IPv4 loopback。草稿可用同一入口再次打开。

## 编辑模块

在 `wwwroot/story.js` 导出 `mount(root, ctx)`；剧情导航会自动加载该文件。死亡剧情通过 `scene`（配置场景名）和 `target`（静态怪物或编排波次的生成点键）选定目标。旧稿省略 `scene` 时，目标键须在所有场景中唯一。下拉列表显示“场景 / 生成点”。固定分区名为 monsters、encounters、levels、stories。GET `/api/sections/{分区}` 返回 `{data,version,refs}`，data 是根字段内部的映射，refs 提供 dungeons（场景名数组）、templates（模板映射）。编辑原记录时保留其余属性；调用 `ctx.changed()` 标记草稿，可设 `ctx.validate` 在保存前检查并抛出可读错误。宿主保存按钮或 `await ctx.save()` 发送 PUT 到同一路径，正文为 `{version,data}`，成功返回新快照。409 表示磁盘版本变化，422 表示校验失败。

保存前从同目录 YAML 建立候选工作区，经 ServerConfiguration 完整加载后只原子替换选中分区文件。版本覆盖整个工作区，引用文件被外部修改同样返回 409。已支持的标量修改保留原文；行式任务步骤调序保留对应行尾注释。更复杂的结构变化可能重新排版并丢失注释，可先检查保存差异。

## 技能、任务与 World

技能分区 skills 显示稳定 ID `basic_melee`，保存到 scene.yaml 的 sceneSpace。存在已接入的 levels 表时，伤害使用等级攻击力。选择场景、生成点和等级后，预演会建立隔离 Scene 并展示真实生产攻击回执。任务分区 quests 使用物品 ID 和 NPC 生成键作为条件；预演通过 Player 协议执行入包、重放与进度查询。

生产源上的任务保存需要 `--published C:/releases/v1/quests.yaml` 指定发布时留存的独立基线，启动时读入。使用 `--draft C:/Temp/new-workspace` 创建的草稿副本可保存不兼容修改；重新打开此目录仍识别为草稿。修改任务 ID、步骤结构或次数时，兼容面板列出受影响的任务和存档含义。发生文件版本冲突时可先导出任务草稿，再重新加载磁盘内容。

World 分区使用 `world-resource.js` 的 `mount(root,ctx)`，数据为 scene.yaml 的 scenes 映射。refs 包括 items、quests、sceneSpace、templates、dungeons。导航选择器为 `[data-key="skills"]`、`[data-key="quests"]`、`[data-key="world"]`，运行回执见 `#preview`、`#trace`，任务兼容结果见 `#compatibility`。
