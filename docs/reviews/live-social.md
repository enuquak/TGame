# 三角色社交、交易与活动实服验收

2026 年 12 月 6 日，Windows 上运行九个 TGame 正式进程，含两台 SceneSvr。Chrome 加载发布后的 Blazor 客户端，经 Gate 的主连接和场景连接操作。账号、角色、公会与订单使用云端 MongoDB 的隔离集合，发现与租约使用 ZooKeeper 的隔离路径。每次浏览器走查用三名独立测试角色。

| 功能 | 客户端操作与服务端结果 |
| --- | --- |
| 邮箱 | 收件人退出后，另一角色寄信。收件人重新登录后读到来信，领取欢迎礼，余额从 0 到 100 币。以同一邮件重领，余额保持 100。[离线收件画面](evidence/live-game/social-mail-offline.png) |
| 好友与公会 | A 向 B 申请好友，B 同意，双方显示已接受，C 的好友列表为空。A 创建公会，B 加入并读到 A 的公会消息。会长由 A 移交给 B，C 没有该会的频道入口。[公会与会长](evidence/live-game/guild-panel-desktop.png) |
| 私聊和场景聊天 | B 在主场景读到 A 的场景消息，身处私有副本的 C 看不到。C 收到 A 的私聊，B 的会话没有这条消息。C 返回原世界后恢复其场景频道范围。[私聊画面](evidence/live-game/social-chat-private.png) |
| 交易所 | 卖家把唯一一条鱼以 1 币上架。两个买家各有 100 币并同时购买。胜者得到一条鱼、余 99 币，另一人仍有 100 币；卖家有 1 币、鱼为零。订单只有一个成交人。[窄屏成交订单](evidence/live-game/market-panel-mobile.png) |
| 活动与排行榜 | 捕到一条鱼获得 10 分，另一客户端看到相同排名。测试赛季于北京时间 04:18:25 截止，服务端冻结榜单。第一名从唯一的奖励信领到 5 份原木，背包从 0 变为 5。[冻结榜](evidence/live-game/social-rank-frozen.png) · [领奖](evidence/live-game/social-rank-award.png) |
| 同组重启 | 重新启动九个进程，所有 ZooKeeper 进程节点的创建事务号更新。Mongo 中最终名次、已领取标志、成交人、公会会长和两条聊天记录均可按原 ID 查回。旧账号的 Player、Soul、背包和任务存档也保留。 |

实测回执内的角色号、消息号、采集结算号和订单号可以逐笔对照。好友、邮件与公会使用同一批角色，短窗结榜及抢单使用另一批角色。场景聊天单独复验时修正了验收脚本对首次自动读消息和空频道的判断。[分项结果与重启复核](evidence/live-game/social-receipts.json)

交易所与公会在 1280×800 和 390×844 的真实浏览器视口复验。正文前景与面板背景的对比度分别为 9.51:1 与 10.09:1，390 像素宽时两个面板都在视口内，订单号折为两行。[尺寸与颜色读数](evidence/live-game/social-panels.json) · [桌面交易所](evidence/live-game/market-panel-desktop.png) · [窄屏公会](evidence/live-game/guild-panel-mobile.png)

活动使用独立测试期号 `river-harvest/launch` 的短截止窗口。它结榜后，`river-harvest/current` 在该演示环境继续接受新的采集积分。仓库示例可从 `activities.yaml` 设置自己的期号、UTC 时间和奖励档位。
