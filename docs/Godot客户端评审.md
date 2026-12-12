# 河湾小镇 · Godot 客户端首轮评审

桌面主入口为 [Godot 工程](../code/client/godot/project.godot)。本轮提交在 `codex/review-integration`，起点为多人农场首轮评审提交 `c1f328e`。只看本轮可以用以下命令。

```powershell
git log --reverse --oneline c1f328e..HEAD
git diff --stat c1f328e..HEAD
```

## 试玩

本机已准备 Windows 版 Godot 4.7.2 .NET 和 .NET 10 SDK。其他工作区可以按 [README](../README.md#启动-godot-桌面客户端) 准备。这里固定 4.7.2，因为这台机器上 4.8 .NET 编辑器导入带 C# 项目的资源时退出，4.7.2 在同一工程上通过导入和运行验证。

1. 在仓库根目录双击 [Start-Client.bat](../tools/scripts/Start-Client.bat)。未传 Gate 地址时会临时运行一套内存服务，关闭首个客户端就会停服并清空数据。请使用临时账号。
2. 注册并登录，创建角色，点击角色名进入场景。按 WASD 或方向键移动，E 与附近目标互动，B 查看背包，Esc 关闭面板。
3. 走到左下方农舍。按 F 领种、选择个人田地、播种。按 E 进入自己的小院。院内按住 Shift 加方向键可以原地转身，浅黄色框是当前操作格。在空格按 E 开垦、播种、浇水。下雨会自动浇水。回到院门附近按 R 离开。
4. 走到出生点上方的矿洞入口，按 E 进入，靠近怪物后按 E 攻击。队长按 C 可复制邀请码。另一名玩家在同一 Gate 的主世界按 C，粘贴邀请码加入副本。
5. 本机开第二个客户端时，保留第一个窗口，在项目根目录用 `.\tools\scripts\Start-Client.bat -Gate 'http://127.0.0.1:<首个窗口显示的端口>/'`。直接双击两次会开启两套独立的临时服务。

## 持久化联机

将 `-Gate` 指向已就绪 GateSvr 的 `BROWSER_LISTEN` 地址，或在启动前设置 `TGAME_GATE`。地址可粘贴到登录页。主连接处理账号、背包、好友和切场，场景连接处理实体采样、移动、互动及农场操作。使用 Godot 不需要发布 Blazor 页面。

好友、聊天、跨账号共耕需要已配置数据库的服务器。两名玩家按 C 交换角色编号，在好友面板中完成申请和接受。院主在小院通过好友列表邀请共耕，好友在主世界通过列表拜访。访客可以帮忙给个人田浇水，授权后可开垦公共地块。院主可在院内空地按 E 打开公仓，收回共耕权限。聊天面板手动读取下一批消息。

## 建议评审顺序

| 顺序 | 重点 | 提交 |
| --- | --- | --- |
| 1 | [客户端引擎](../code/client/engine/GateChannel.cs) 独立编译，WebSocket 交换和超时不依赖业务、Shared 或 Godot | `20c3b16` `61f7535` |
| 2 | [共享协议名](../code/shared/csharp/GateOperation.cs)、角色回执、增量快照、服务端下发的障碍格和小院边界 | `84a2f25` `e6cef3e` `f67b0c4` |
| 3 | [业务会话](../code/client/logic/GameSession.cs) 负责双连接、移动、切场、互动和背包 | `7b4c566` `138779f` `d9c0461` |
| 4 | [菜圃与公仓](../code/client/logic/GameSession.Farm.cs)、[好友和聊天](../code/client/logic/GameSession.Community.cs) 共用 Shared 的业务协议 | `416178f` `e184cf4` `6638734` |
| 5 | [两名玩家的 Gate 检查](../code/tests/engine/ClientSessionChecks.cs)，关注场景隔离与权限 | `7bc8a9d` `1ab5cde` |
| 6 | [Godot 主场景](../code/client/godot/Main.tscn)、主题、登录、视野和按键 | `5b5d8b3` `fe1d420` `d5a594e` `e97e46d` `01b81a1` |
| 7 | 菜圃、工坊、共享土地与社交界面 | `2c93919` `a42267b` `1ec616c` |
| 8 | [美术资源及提示词](Godot美术资源.md)、地表与图集格序 | `d5125e8` `1e3f400` `72c7626` |
| 9 | 本机试玩服务和 [Windows 入口](../tools/scripts/powershell/Start-Client.ps1) | `176dd83` `c919029` |

表格按阅读主题组织。整合时保留分支原提交顺序，部分检查在后续功能提交中也有扩展。

## 本轮验证范围

- Windows 上已编译 Godot 和浏览器客户端。Godot 已完成资源导入、无窗口启动、实际渲染，并验证脚本成功和指定无效编辑器路径时的退出码。
- 使用本机临时 Gate 验证了两个玩家同屏、注册建角、移动、进出院子、个人田和共耕地播种、雨天自动浇水、晴天手动浇水、进矿洞和攻击。
- `--client-session` 通过真实 WebSocket 和内存节点验证双人增量同步、切场、背包、种植与组队入场。`--client-community <mongod.exe 路径>` 使用临时 MongoDB 验证好友、私聊、拜访、共耕授权和收回。后者覆盖业务会话，未逐项操作社交界面。
- Godot 仍未覆盖网页端的全部功能。剧情任务面板、集市、公会、邮件、活动及码头建设等功能仍在 [浏览器调试端](../code/client/app/) 验证。未跑全量回归、跨机器联机或压力测试，也未打包独立发行版。
