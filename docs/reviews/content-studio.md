# 内容制作台验收

仓库根目录运行 `dotnet run --project tools/content-studio` 后打开终端打印的本机地址。使用 `-- --config <server.yaml> --draft <新的目录>` 可复制一套独立草稿。每次保存都用真实 ServerConfiguration 校验完整候选配置并检查工作区版本。

| 作者操作 | 核查结果 |
| --- | --- |
| 实体、副本、等级和剧情编辑 | 实际创建一只 13 HP 模板怪，编排两波，设置攻击数值，写入剧情，再由两名角色在正式服务中通关、续演。[制作到通关](live-authoring.md) |
| 技能预演 | 使用 Scene 的攻击逻辑，三次有效攻击得到 8、4、0 HP，同一时刻立即再次攻击被冷却拒绝，重放末击仍得到原回执。[技能回执](evidence/live-game/studio-skill.png) |
| 任务预演 | 缺少背包收据的 Gather 被拒绝。两次投递同一收据均显示 1/2，下一份不同的木材收据推进到 2/2 并完成。[事件序列](evidence/live-game/studio-quest.png) |
| 地图资源编辑 | 在地图上新建鱼群模板并摆放于 (5,5)。库存一份同时被采集两次时只有一次成功，20 秒后第二轮补满。保存后从编辑器接口回读稳定的放置与模板 ID。[资源地图](evidence/live-game/studio-map.png) · [库存预演](evidence/live-game/studio-world-resource.png) |

浏览器预演运行在独立草稿及临时场景。地图发布短测另行将候选 YAML 送入服务端库存入口，核对放置、产物、到期及旧版本拒绝。[结构化回读](evidence/live-game/studio-tools.json)
