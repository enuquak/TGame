# 河湾小镇 · Godot 完整迁移评审

桌面入口为 [Godot .NET 工程](../code/client/godot/project.godot)。本轮从 `9c0df6f` 开始，接续 [首轮迁移](Godot客户端评审.md)，共 31 个代码和测试提交。所有改动在 `codex/review-integration`，评审时保留提交顺序。

## 本机试玩

在工作树根目录执行下面三种启动方式之一。Godot 4.7.2 .NET 目录和 SDK 要求见 [README](../README.md#启动-godot-桌面客户端)。

| 用途 | PowerShell 命令 |
| --- | --- |
| 完整试玩 | `.\tools\scripts\Start-Client.bat -Mongo 'C:\Program Files\MongoDB\Server\8.3\bin\mongod.exe'` |
| 轻量试玩 | `.\tools\scripts\Start-Client.bat` |
| 已有 Gate 或第二名玩家 | `.\tools\scripts\Start-Client.bat -Gate 'http://127.0.0.1:<端口>/'` |

- 完整试玩传入本机的 `mongod.exe` 路径。启动器使用回环地址、随机端口、独立临时目录和一次性账号。关闭首个客户端会停服、删除试玩库和临时存档。请使用临时账号。
- 轻量试玩用内存账号与存档。好友、跨账号共耕、聊天、公会、邮箱、交易所和活动榜需要数据库。轻量试玩仍可体验组队、任务、农场和展台。
- 第二名玩家用首个窗口打印的 Gate 地址加入同一局。需要长期保存时，连接已配置存储的 GateSvr，地址取其 `BROWSER_LISTEN` 日志。也可通过 `TGAME_GATE` 指定地址，启用本机临时库前先清空该变量。
- [浏览器客户端](../code/client/app/) 留作调试。使用 Godot 无需先发布 Web 页面。

## 建议试玩顺序

| 步骤 | 操作与观察点 |
| --- | --- |
| 1 | 注册、建角。用 WASD 或方向键移动，E 互动，也可直接点击附近目标。Esc 收起面板，J 打开手册。 |
| 2 | 在出生点和守桥人交谈，接下委托。沿目标标记采集银鳞鱼。B 看背包，J 查看任务、钓讯、活动名次和奖励。守桥人还可收礼和传授食谱。 |
| 3 | 打开手册中的邮箱，领取欢迎礼。到农舍按 F 领种、播种，进入商店批量买种，观察余额和换日倒计时。丰收集市可参展和查往届。码头收集板显示修缮缺口与栈桥位置。 |
| 4 | 两个角色按 C 交换编号，加好友、私聊、拜访小院和授权共耕。在院中用 Shift 加方向键转身，E 操作面前地块。检查撤回权限后访客能否继续操作。 |
| 5 | 用 J 或 C 建会和查找加入。两人分别参与共建，会长发布公告，成员在公会频道交谈。交易所可出售或求购，输入的是整单总价。用另一角色买入或供货，核对余额和背包。 |
| 6 | 击败主世界苔角兽可触发剧情。用手册继续中断的剧情。在矿洞按 C 复制邀请码，B 查口粮，受伤后进食。倒地按 E 重试本波。单人挑战可在一层重新开始，二层先走木梯。 |

## 评审顺序

```powershell
git log --reverse --oneline 9c0df6f..5d8382a
git diff --stat 9c0df6f..5d8382a
```

| 提交 | 重点 | 建议先看 |
| --- | --- | --- |
| PORT01–03 | 背包、剧情、任务和未确认写入 | [任务回执](../code/client/logic/GameSession.Journal.cs)、[请求号](../code/client/logic/GameSession.Commands.cs) |
| PORT04–07 | 委托、赠礼、展台和码头 | [场景业务](../code/client/logic/GameSession.River.cs) |
| PORT08–15 | 邮件、活动、好友、聊天、公会、交易与双人检查 | [公会和聊天](../code/client/logic/GameSession.Community.cs)、[交易](../code/client/logic/GameSession.Market.cs)、[交易界面](../code/client/godot/Main.Market.cs) |
| PORT16–17 | 临时库、试玩服务和启动参数 | [临时库](../code/tests/engine/LocalGateDatabase.cs)、[启动脚本](../tools/scripts/powershell/Start-Client.ps1) |
| PORT18–23 | 口粮、工坊、世界分块、场景重连、收竿重试和鼠标操作 | [角色会话](../code/client/logic/GameSession.cs)、[互动](../code/client/logic/GameSession.Actions.cs)、[地图](../code/client/godot/RiverMap.cs) |
| PORT24–31 | 未确认操作、聊天草稿、受击反馈、小院刷新、背包对账和采集反馈 | [界面入口](../code/client/godot/Main.World.cs)、[客户端检查](../code/tests/engine/ClientSessionChecks.cs) |

[客户端引擎](../code/client/engine/) 负责 WebSocket 收发和超时。[业务层](../code/client/logic/) 使用共享协议和枚举，处理角色、场景、回执与重试。[Godot 层](../code/client/godot/) 处理输入、面板、绘制和美术资源。桌面端业务代码引用了 [GateOperation](../code/shared/csharp/GateOperation.cs) 中的两条路径和 29 个操作。

主连接有效时，场景掉线可按 E 重新领票。未决切场保留目的地和原请求号。手册中出现“确认上次操作”时，用它核实写入结果。登录连接断开后需要重新登录，先检查订单和库存。客户端只在当前会话内保留未决请求。

## 已做的定向验证

- Godot 与 Blazor 编译、Godot 资源导入和无窗口启动。BAT 加 `-Mongo`、`-Check` 成功退出，互斥参数返回非零。
- `--client-session` 检查入场、场景重连、分块、任务、赠礼与委托、展台、种植、小院、组队和口粮读取。
- `--client-community <mongod.exe>` 检查加好友、私聊、拜访、共耕、撤权与解除好友。 `--client-town <mongod.exe>` 检查公会、公告、频道、邮件、活动、双向交易及撤单对账。两个检查均使用隔离的本机 MongoDB。
- 实际渲染窗口走过接委托、查往届、打开码头、采鱼上榜、领附件、发布求购、建会、参与共建、批量买种、矿洞口粮、受击与剧情继续和跳过。期末发奖、网络故障下的每种重试和每一项界面操作未逐一实测。
- 本轮没有执行整个仓库的回归、压力测试、跨机器联机或独立发行包导出。
