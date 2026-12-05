# 剧情、动画与编辑器验收计划

## 内容契约

工具读取和保存完整 stories.yaml。target 对应场景静态怪物或 encounters.yaml 波次成员的 spawn key。默认条目如下。

```yaml
stories:
  mossling_intro:
    trigger: monsterDeath
    target: mossling
    steps:
      - { kind: text, text: "苔灵倒下了。" }
      - { kind: cue, cue: spotlight }
```

当前枚举完整列于示例。text 和 cue 互斥，顺序即时间线，至少一步。已发布剧情 ID 及步骤顺序应稳定，破坏性改版以新 ID 发布。服务启动时严格解析并检查目标和步骤。

## STORY01 权威状态机

Scene 依据存活怪物、距离、可见性及冷却接受攻击，只有致死命中的回执附带 spawn key。Gate 校对目标与序号，代持有该角色的会话将回执目标交给 Base。浏览器仅能读当前帧或提交已显示步骤的选择。Base 按角色串行检查 Gate 身份、控制权和入场版本。Player 存档以剧情 ID 记一次账。缺席表示未触发，首杀写 0；普通确认推进一格；最后一步或跳过写 -1。旧游标重试返回当前帧。多个命中剧情按配置次序呈现。

加载存档后读取首个活动帧，发回成功前等待脏字段保存。跨 Scene 与 Base 无分布式事务。原会话和 visit 尚在时，同一 requestId 可重放 Scene 内存回执并重试 Base。若 Scene 已裁定击杀、Base 尚未持久化且原回执已随进程或 visit 丢失，当前没有持久事件发件箱可以自动补发；需凭业务记录人工核实，不能凭客户端上报补记。

## ANIM01 表演轨道

攻击与受击读取已接受命中回执，死亡保留末帧位置播放退场，服务端仍立即移除死亡实体。剧情文本与聚光分别显示，玩家确认或跳过后等待新帧。减少动态效果时采用静态提示。切场、重连和离开清空本地表演，重新 attach 后从 Base 读取游标。浏览器计时器只控制表现。

## STED01 工具接口

tools/content-studio/wwwroot/story.js 导出 mount(root, ctx)。ctx.data 为 stories 根下的映射；ctx.changed() 标记待保存，ctx.validate() 校验当前草稿并更新 ctx.data。宿主 GET/PUT /api/sections/stories 管理版本冲突和完整配置校验，插件只管理节点内的编辑和预览。存档字段 PlayerAttributes.story_cursors 的编号为 20。

## CLI 与编排集成

在仓库根目录执行以下窄范围命令。monster-death 检查 Scene 战斗和观察者终结边；story-progress 使用真实 Player 与序列化存档路径、内存存储传输验证恢复、重投与跳过。两者都可独立运行。

```powershell
dotnet run --project code/tests/engine -- --monster-death
dotnet run --project code/tests/engine -- --story-progress
```

执行 `dotnet run --project tools/content-studio -- --config ./code/server/config/server.yaml` 打开剧情页。运行时从静态与波次出生点校验引用。FirstDungeon 的默认首领剧情绑定 reed-warden，主世界样例绑定 mossling。任意顺序的多怪团灭可另定义整波完成事件。

观察者按连续权威帧的 HP 下降播放受击；死亡只消费死亡边，使用上一帧实体位置播放受击退场。普通 AOI 移出没有死亡边。移动插值使用权威坐标，减少动态效果时立即更新位置并用姓名牌静态提示。

## 实服验收

1. 用默认配置启动 Gate、Scene、Base 和存储，通过浏览器登录新角色。确认初始剧情为空；越距或冷却拒绝不能开启剧情。
2. 在主场景击杀 mossling，检查攻击、受击、死亡、单次死亡边和首句文本；同 requestId 重试仍为同一次命中。
3. 确认首句进入聚光；重发旧游标应停在聚光。断开重挂，再退出登录重新选角，核对相同步骤。跳过后重新登录应仍结束。
4. 切场和离开时检查动作节点、聚光和旧按钮的清理。以旧版本提交选择须被拒绝。浏览器启用减少动态效果后复测静态反馈。
5. 注入 Base 保存失败，检查失败可见，保持 visit 重试原 requestId 后存档只出现一个剧情游标。单独记录永久丢失回执时的补偿边界。
6. 在编辑器修改台词和步骤顺序，预览、保存、重新加载，重启服务后使用新角色验证。输入未知 cue 或不存在的怪物 key，验证服务器拒绝。
