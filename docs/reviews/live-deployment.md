# 基础设施停启与双客户端实战记录

2026-12-06，Windows 本地运行 Gate、Login、Base、Scene、Router、DBMgr、Profile、GM 八个正式进程。服务使用项目 SSH 隧道连接云端 Docker 中的 ZooKeeper 和 MongoDB。验证在独立的 ZooKeeper 路径和 Mongo 集合中进行。

| 操作 | 实际观测 |
| --- | --- |
| 注册、创建角色、入场并采集 | Player `122773812650463232` 绑定 Soul `122773813170536449`。背包有一份 wood，收集原木任务为 1/2。浏览器通过 Gate 进入 FirstDungeon 并回到主世界。[首轮回执](evidence/live-game/first.json) |
| 停止八个进程 | ZooKeeper 释放八个进程节点、两个场景租约。Mongo 账号、角色和版本 3 的存档仍可认证读取。[运行中](evidence/live-game/infra-before.json) · [全部停机](evidence/live-game/infra-stopped.json) |
| 重新启动并登录原账号 | 八个进程重新登记且节点创建事务号更新。场景实例 ID 更新，Player 与 Soul 保持原值，木材及任务进度恢复。[服务及存档](evidence/live-game/infra-after.json) · [重登回执](evidence/live-game/restore.json) · [浏览器](evidence/live-game/restore.png) |
| 双客户端战斗 | 攻击者和观察者进入同一个 MainWorld。攻击三次，苔角兽生命为 12 → 8 → 4 → 0。两端均看到终结边与移除。用原动作 requestId 和序号重试，末次回执一致，之后四帧均已移除目标。[逐击记录](evidence/live-game/fight.json) · [命中画面](evidence/live-game/fight-hit.png) · [旁观者画面](evidence/live-game/fight-observer-final.png) |

启动使用 `tools/scripts/StartAll.bat` 和专用配置入口 `TGAME_SERVER_CONFIG`。Mongo 密码由宿主环境传入。客户网页与两条 WebSocket 由 Gate 的 `BROWSER_LISTEN` 地址提供。停机和重启保留同一组测试集合，登录后同时核对存档与浏览器回读结果。
