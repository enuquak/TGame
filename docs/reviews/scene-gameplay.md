# 实体、场景与玩法逐项评审

每个分支比表中上一分支多一个提交。点击分支名可直接查看该项相对父提交的代码差异。此页的 83 项截至 `browser-UIQ02`。实体线程的起点是 `09fcb505`，场景开发从 E25 接续。

后续 55 项涵盖云端 ZooKeeper 和 MongoDB 联调、内容制作、大世界分块与玩家系统。最新累计代码在 `story-STORY02`。[后续评审清单与实服验收](2026-12-06-game-systems.md)

## 浏览器验收

| 走查 | 实际结果 | 记录 |
| --- | --- | --- |
| C05 · 两个浏览器会话 | 各自注册、登录、建角，在主场景互见。WASD 移动和失焦停止，副本隔离、返回原场景和刷新重登均通过。 | [结果](evidence/scene-gameplay/C05/result.json) · [双端回执](evidence/scene-gameplay/C05/events.jsonl) |
| C06 · 一个新角色 | 采集原木入包，与守桥人交谈后捕鱼完成「向导的委托」。同一只苔角兽的生命依次为 12 → 8 → 4 → 0，死亡后从视野移除。同一鱼群从耗尽恢复到 1/1。 | [结果](evidence/scene-gameplay/C06/result.json) · [玩法回执](evidence/scene-gameplay/C06/events.jsonl) |

两人分处副本和主场景时，双方只看见本场景的角色。返回主场景后，两人再次同屏。[A 在副本](evidence/scene-gameplay/C05/07-dungeon-isolation-A.png) · [B 在主场景](evidence/scene-gameplay/C05/07-dungeon-isolation-B.png) · [两人同屏](evidence/scene-gameplay/C05/08-world-reunited-A.png)。

界面随服务端确认更新背包、任务和怪物生命。[采集入包](evidence/scene-gameplay/C06/03-harvest-inventory-A.png)、[向导对话和任务](evidence/scene-gameplay/C06/04-dialogue-quest-A.png)、[鱼群耗尽](evidence/scene-gameplay/C06/04b-fish-depleted-A.png)、[怪物受击](evidence/scene-gameplay/C06/05-monster-hit-A.png)、[任务完成、怪物离场和鱼群恢复](evidence/scene-gameplay/C06/06-guide-completed-monster-defeated-A.png)。

两轮均使用 Chrome、发布后的 Blazor 客户端及真实 Gate WebSocket。Gate、Login、Base、Scene、Router、DBMgr 各有一套 IoC 容器和逻辑线程，运行实际的实体与业务处理。节点间使用进程内连接，发现、账号与角色存档使用隔离的内存后端。玩法截图取自 UIQ02 在同一流程的复验，任务面板的 NPC 名称与地图名牌一致。定向检查也覆盖任务存档和双玩家场景往返。C07 的端口短测覆盖内部 HTTP/2 LinkService 和浏览器 HTTP/1 首页、WASM 与双连接。外部 ZooKeeper 和 MongoDB 的部署联调尚未执行。

## 运行与提案范围

本机浏览器地址取自 GateSvr1 的 `BROWSER_LISTEN.detail`。[正常 Gate 启动说明](https://github.com/enuquak/TGame/blob/browser-UIQ02/README.md#打开浏览器客户端) · [浏览器验收命令](https://github.com/enuquak/TGame/blob/browser-UIQ02/code/tests/browser/README.md)。

本版两种场景同驻 `SceneSvr1`，主场景是 `World`，副本是 `Dungeon`。Player 持有固定 SoulId，场景实例的 SinglePoint 持有资源轮次、结算与怪物状态。跨 SceneSvr 的 Soul 交接（X01–X04）和大世界分区保留为后续方案。详见[场景方案](../superpowers/plans/2026-12-05-scene-soul.md)、[AOI 方案](../superpowers/plans/2026-12-06-scene-aoi.md)和[登录方案](../superpowers/plans/2026-12-06-login-flow.md)。

初版攻击回执保留到本次入场结束，以便断线或超时后按原请求重放。长时间留在同一场景时，回执占用随攻击请求数增长。

## 实体与线程

| 单项差异 | 评审内容 |
| --- | --- |
| [entity-thread-E01](https://github.com/enuquak/TGame/commit/8cddd018e61a47ae37b098fbba1c180d5b83c77a) | 实现进程逻辑线程与有界 MPSC 环形队列 |
| [entity-thread-E02](https://github.com/enuquak/TGame/commit/00491ff83992e3f3895e32cffa1108d645c42356) | 支持逻辑线程异步续体与停机收尾 |
| [entity-thread-E03](https://github.com/enuquak/TGame/commit/5239d4f2d1e1f2c17f6ea8a87c3eac1c46efe925) | 区分创建请求和活跃实体并按进程组装 |
| [entity-thread-E04](https://github.com/enuquak/TGame/commit/ffadb3204dbfef77b6b7cb2723f71117160687a5) | 按进程占号代际登记和撤销 Router 实体归属 |
| [entity-thread-E05](https://github.com/enuquak/TGame/commit/f933772d90c7dde088a7a31d5d19d23d3a6d1dbe) | 在当前全体 Router 确认后激活实体并补齐登记 |
| [entity-thread-E06](https://github.com/enuquak/TGame/commit/f542a52e1bb37ad08db8eb622b747875f7c956f9) | 用 proto 多参数适配按实体 ID 派发请求和通知 |
| [entity-thread-E07](https://github.com/enuquak/TGame/commit/03f3210c7bff3f82169565afe367f33acd117f61) | 经 Router 转发实体 RPC 并传播取消与截止时间 |
| [entity-thread-E08](https://github.com/enuquak/TGame/commit/4f33c0327d9037547619cb6872fe0db0abb26832) | 关闭实体入口并撤销登记、取消和排空在途处理 |
| [entity-thread-E09](https://github.com/enuquak/TGame/commit/59fb45398427481696a6c5b6848ed41b90d5dc18) | 在进程就绪后管理 Base 和 DBMgr 的 SinglePoint 生命周期 |
| [entity-thread-E10](https://github.com/enuquak/TGame/commit/f2c048d7bd92dd2b0062f98d762c713725299e71) | 通过单个 Router 按进程类型广播单向通知 |
| [entity-thread-E11](https://github.com/enuquak/TGame/commit/0bcb77a093bb6d1ff098cd45277619695b96d365) | 用 proto option 按属性路径解析持久性与可见性 |
| [entity-thread-E12](https://github.com/enuquak/TGame/commit/6e79dba0bbdd9b4af8543de27ebce8926c1d4c57) | 从协议描述符生成逻辑线程上的标量属性访问器 |
| [entity-thread-E13](https://github.com/enuquak/TGame/commit/4aaa6dd4906b9592c8de06f358fa1adaae19b3fa) | 绑定嵌套属性并沿完整路径传递变化 |
| [entity-thread-E14](https://github.com/enuquak/TGame/commit/7250dec43a7f6f2cef9681dda81943d93234602a) | 生成受控列表并跟踪集合和元素修改 |
| [entity-thread-E15](https://github.com/enuquak/TGame/commit/e37c51258ae83dcbbd0530f22d2d905fffde99c0) | 生成受控 map 并跟踪键值变化与解绑 |
| [entity-thread-E16](https://github.com/enuquak/TGame/commit/04ef94a12323f1838ce3b975150eca9545c09743) | 生成独立的持久属性全量快照并原子恢复 |
| [entity-thread-E17](https://github.com/enuquak/TGame/commit/4726fd23c93c68ea0a72b0f1e6ad9d1e62e1a8ab) | 按顶层属性采集差量并只确认已保存的脏版本 |
| [entity-thread-E18](https://github.com/enuquak/TGame/commit/30fe3ad380216cb42fec1ab7ac1d2d1cdf1bbeeb) | 按持久 ID 选择固定 DBMgr 并有界串行存储同一实体 |
| [entity-thread-E19](https://github.com/enuquak/TGame/commit/ff84bc00f5346f7da1272800dc0e61d2b1392e89) | 接入 DBMgr 的 Mongo 全量存档和版本化读取 |
| [entity-thread-E20](https://github.com/enuquak/TGame/commit/b6057b392ce5714113146316f7773d1bfc436ea7) | 原子写入属性差量并持久记录可重放的保存回执 |
| [entity-thread-E21](https://github.com/enuquak/TGame/commit/830ddb43713368235d4cfa2155a60c067201aee0) | 接通实体主动保存、顺序确认和未知结果重试 |
| [entity-thread-E22](https://github.com/enuquak/TGame/commit/b3b5e53464d5d12c92c9a12732f9294701a5e3df) | 按 YAML 周期错峰调度有界批量存盘 |
| [entity-thread-E23](https://github.com/enuquak/TGame/commit/27a9d798cd3e56f09e1452c3e1bbc29c7b1570cb) | 按原持久身份恢复存档后再登记并发布实体 |
| [entity-thread-E24](https://github.com/enuquak/TGame/commit/e217b53ec616bc5187eb61e55a1e740abd6b4e61) | 冻结销毁实体并在正常停机前等待最终存盘确认 |
| [entity-thread-E25](https://github.com/enuquak/TGame/commit/9d8681b15e29bc653da9bf20ad3d33908586f3f6) | 接入可创建和恢复的 Base 计数实体并验证完整存盘流程 |

## 场景实例、SinglePoint 与固定 PlayerSoul

| 单项差异 | 评审内容 |
| --- | --- |
| [scene-soul-S01](https://github.com/enuquak/TGame/commit/3610a5bbbe8fe1681129ef8c919853a89d2ad428) | 在逻辑线程创建和查询独立场景实例 |
| [scene-soul-S02](https://github.com/enuquak/TGame/commit/b3c0a0252c88ef5a560b50d879d6c7398eef9eb3) | 每个场景以独立 SinglePoint 持有属性并提供实体入口 |
| [scene-soul-S03](https://github.com/enuquak/TGame/commit/29f79d77d37694a59d8fc1fd2e5a14d42eaee391) | 按配置承载场景并在登记后发布临时入口 |
| [scene-soul-S04](https://github.com/enuquak/TGame/commit/aa2b7507abedec34d689c6c6d32afe1657cd0ec2) | 保存玩家固定 SoulId 并在角色恢复时校验 |
| [scene-soul-S05](https://github.com/enuquak/TGame/commit/e4b37cc4d0ef5b2b84910872304573757adade7c) | 为预分配实体 ID 复用登记屏障、冲突检测和失败回滚 |
| [scene-soul-S06](https://github.com/enuquak/TGame/commit/b1105536ca3d643e746cfebabde90114ad02392d) | 通过实体 RPC 确认 Player 和 PlayerSoul 的固定双向关系 |
| [scene-soul-S07](https://github.com/enuquak/TGame/commit/8128322dbb7b9dd1a5b9d7f8929f5059478fa9a8) | 由 Base 发起主场景入场并在登记确认后接纳玩家 Soul |
| [scene-soul-S08](https://github.com/enuquak/TGame/commit/39a6dec29115bdcae68237d0cbf27c87d81609ce) | 签发进场版本并拒绝过时回报、重放同一切场请求 |
| [scene-soul-L01](https://github.com/enuquak/TGame/commit/2aae14d25b1c2de597705fbd96c32fbd004bbff5) | 在同一 SceneSvr 上移交活跃 Soul 的场景成员资格 |
| [scene-soul-S09](https://github.com/enuquak/TGame/commit/e6a82715ed447810d1e8fb3238c8c4d9047349b4) | 根据场景配置进入副本，重复请求返回原入场结果 |
| [scene-soul-S10](https://github.com/enuquak/TGame/commit/d0fbe77896424d6606f820c167672c63e5b8c0da) | 退出副本并核对原主场景实例 |
| [scene-soul-S11](https://github.com/enuquak/TGame/commit/0de0c9e123da25785e56aff27ba4df795049e47b) | 经 Gate、Base、Scene 与 Router 协议核对两名玩家往返 |

## 场景 AOI 与移动

| 单项差异 | 评审内容 |
| --- | --- |
| [scene-aoi-A01](https://github.com/enuquak/TGame/commit/db2c8e8451b38d41d686d2aa834f501b7b527212) | 按场景实例和配置半径维护成员可见集 |
| [scene-aoi-A02](https://github.com/enuquak/TGame/commit/27b4390d66adf31d95b159bf936fe9777d0a12b9) | 顺序记录去重的观察边与销毁离场 |
| [scene-aoi-A03](https://github.com/enuquak/TGame/commit/b857ee7c9fcd1e376b2b70434e3b66438c8d62ee) | 在进场版本提交时重建关系并屏蔽旧版离场 |
| [scene-aoi-A04](https://github.com/enuquak/TGame/commit/531d6018245c9cd5238fd3ee3484b80eef8b21d2) | 通过 Gate 场景 RPC 交付可续读视野和分级属性 |
| [scene-aoi-W01](https://github.com/enuquak/TGame/commit/b164293848aca0e1f295b70decad059e6b574457) | 在 SceneSvr 逻辑线程处理权威 WASD 移动 |

## 账号、角色与双连接

| 单项差异 | 评审内容 |
| --- | --- |
| [login-R01](https://github.com/enuquak/TGame/commit/2655927984041efd6e2bee63ca25a0a3b8687992) | 由 Login Account 经 DBMgr 注册并验证唯一账号 |
| [login-R02](https://github.com/enuquak/TGame/commit/612ed3520cac6c286d07a55984879f1df1f7fc1a) | 预留固定角色 ID 并在 Player 存档后确认账号归属 |
| [login-R03](https://github.com/enuquak/TGame/commit/d4e4cd99e4f321a2f10ac276927fc6bfc813d8d6) | 持久绑定角色显示名并支持账号会话关闭重放 |
| [gate-G01](https://github.com/enuquak/TGame/commit/d1391cac738964c483449fda3aad8d93949ec414) | 通过同一浏览器主连接完成 Login 到 Base 的幂等移交 |
| [gate-G02](https://github.com/enuquak/TGame/commit/70d42217e2802e883dced5d16e663defd4d09821) | 绑定场景票据和第二条 WebSocket 并验证切场重试与回收 |
| [gate-B01](https://github.com/enuquak/TGame/commit/d2f833d1adf0201db64de7f6f9634ee3508557cd) | 按 Gate 代际和会话认领 Player 并按入场版本回收 Soul |
| [gate-B02](https://github.com/enuquak/TGame/commit/8a7999eb6b2eda8ec774915a29579201899e5235) | 接通 Gate 分布式双连接后端并验证认证、移动重连和实体回收 |

## 浏览器注册、选角与场景往返

| 单项差异 | 评审内容 |
| --- | --- |
| [browser-C01](https://github.com/enuquak/TGame/commit/b3f82014fedb3ad784da14671a4fea729da22b6f) | 接入 Gate 注册登录、创建与选择角色 |
| [browser-C02](https://github.com/enuquak/TGame/commit/98ed71d733b3a0d1472e536bf76c8e647963a985) | 保留主连接并以场景快照绘制像素地图和实体 |
| [browser-C03](https://github.com/enuquak/TGame/commit/9e8c422a19eaf0b0863dbacc72ca779d554be934) | 持续采样 WASD 并按 Scene 确认坐标移动 |
| [browser-C04](https://github.com/enuquak/TGame/commit/ba9088b87865cbb10c4e876b9b9acbd490b358ed) | 凭版本与幂等请求往返副本并隔离过期回报 |

## 账号存储与连接生命周期

| 单项差异 | 评审内容 |
| --- | --- |
| [login-R04](https://github.com/enuquak/TGame/commit/efb7285be8bf3378d15b5bdce107d9a17fa68bf5) | DBMgr 首次访问时打开可配置的账号与角色集合 |
| [login-R05](https://github.com/enuquak/TGame/commit/eb51f3b3bd27a22b3f3dcc6c6ca79c7f5fd95a99) | Account 业务进入实体处理计数并随会话到期或卸载取消 |
| [login-R06](https://github.com/enuquak/TGame/commit/fca22f5eeb359e199f22fdd4d0c935fa5f1575a0) | Gate 主连接建立时登记 Account 并复用至移交或关闭 |

## 双人浏览器验收

| 单项差异 | 评审内容 |
| --- | --- |
| [browser-C05](https://github.com/enuquak/TGame/commit/882acf52908fe63096df035166b3d3c00a03df5d) | 两个隔离浏览器会话实测注册、四向移动、视野隔离、返回和重登 |

## NPC、Monster 与场景资源

| 单项差异 | 评审内容 |
| --- | --- |
| [world-N01](https://github.com/enuquak/TGame/commit/2569b7f3b746ec94a949fa148ac984d762accf76) | 从场景 YAML 创建登记后的 NPC 并随实例关闭 |
| [world-N02](https://github.com/enuquak/TGame/commit/1d56acf493c909ed5a5f716cc60b9db63caa2327) | 按 AOI 显隐守桥人并绘制草帽像素形象 |
| [world-M01](https://github.com/enuquak/TGame/commit/35e392568f39e6175498103ec38801cfb881b908) | 按主场景和副本配置创建静止 Monster |
| [world-M02](https://github.com/enuquak/TGame/commit/1e2dcde4e8ec53665098358574937ab1a00fefab) | 向 AOI 发布 Monster 并绘制双角兽 |
| [world-RES01](https://github.com/enuquak/TGame/commit/d323fbc059a7d5b3d26da88c90311f29e83756e5) | 按场景生成独立树草鱼点位并绘制资源图像 |
| [world-RES02](https://github.com/enuquak/TGame/commit/78de333e13e041d1c259511d0caa689011d313ba) | 场景属性保存资源轮次、存量与补充截止时间 |
| [world-RES03](https://github.com/enuquak/TGame/commit/49cd0a74fba98566861ca4bd847117a8dae37a2e) | 按角色请求幂等结算并保存待入包及确认回执 |

## 物品与背包

| 单项差异 | 评审内容 |
| --- | --- |
| [items-INV01](https://github.com/enuquak/TGame/commit/d2a2be0828aa755a66fbdc75db79054c6f2058fc) | 从 YAML 目录向角色提供权威物品名称 |
| [items-INV02](https://github.com/enuquak/TGame/commit/1f002a21577f88aedb88e76bb3cc61867860d4ed) | 恢复角色持久背包并按归属查询快照 |
| [items-INV03](https://github.com/enuquak/TGame/commit/841eb544e300081dda72b2aca922cde35aacda89) | 原子保存服务端结算收据和库存并在确认后应答 |

## 任务触发器与持久进度

| 单项差异 | 评审内容 |
| --- | --- |
| [quest-Q01](https://github.com/enuquak/TGame/commit/4101c32e031999fa007852dd5874d7b50d25d2a9) | 按任务配置匹配已入包采集和确认交谈事件 |
| [quest-Q02](https://github.com/enuquak/TGame/commit/f0bfcc5da62882b89002a1644de6c34f84ca58e9) | 将任务命中收据与推进次数一并归档并按原事件重试 |
| [quest-Q03](https://github.com/enuquak/TGame/commit/fab8b0526e8c869880fa644c61ed0932b708a127) | 按步骤推进至完成并提供角色持久任务快照 |

## 玩家面板、采集与对话

| 单项差异 | 评审内容 |
| --- | --- |
| [browser-UII](https://github.com/enuquak/TGame/commit/5d20b62f2e4d6e7b2dad973706c63dd37b5dbf8a) | 客户端通过 Base 主连接刷新角色物品目录与背包 |
| [play-INT01](https://github.com/enuquak/TGame/commit/46a7baa5bb006f35fde3ab5467a760bcc38342cc) | 场景套接字校验目标并按原请求完成资源入包和确认 |
| [play-INT02](https://github.com/enuquak/TGame/commit/dac31bd5667cb3eaff04122ac3642f1560e8e916) | 按会话和距离确认 NPC 对话并向角色投递稳定任务事件 |
| [browser-UIQ](https://github.com/enuquak/TGame/commit/8505bcabc649fb63be795593085c7fc079599097) | 客户端显示角色任务的当前步骤、计数和完成状态 |

## 怪物行为树、寻路与战斗

| 单项差异 | 评审内容 |
| --- | --- |
| [monster-BT01](https://github.com/enuquak/TGame/commit/8ef082b937dc4278e19cd9a1feb4e715225fd3f0) | 场景逻辑线程定时执行怪物决策并公开节点状态 |
| [monster-BT02](https://github.com/enuquak/TGame/commit/b43a2b6e96d315a7d77536c500a88725ecf3eda8) | 按实例障碍与有界 BFS 逐格巡逻追踪并刷新视野 |
| [combat-BAT01](https://github.com/enuquak/TGame/commit/99e40959c63d18985358059bb4ca6a3ce70e6e5a) | 以 Gate 身份和本次入场校验攻击并重放回执 |
| [combat-BAT02](https://github.com/enuquak/TGame/commit/ce4b9d52da7b1a88dea4f86ae66329010474b236) | 权威扣减怪物生命并在双端视野同步血量 |
| [combat-BAT03](https://github.com/enuquak/TGame/commit/e7b516d208e8ddc83b7a7043600437e620741f4f) | 唯一确认怪物死亡并向观察者交付终态离场 |
| [browser-UIB](https://github.com/enuquak/TGame/commit/9854b6079d0cbdd69a49772d3f9a18ed7bf81b6e) | 通过场景连接发起攻击，显示服务端生命和死亡提示 |

## 正常 Gate 入口与玩法浏览器验收

| 单项差异 | 评审内容 |
| --- | --- |
| [browser-C07](https://github.com/enuquak/TGame/commit/9b78f340716cde1d3233043e3548fe0c32a38fed) | 从正常 Gate 地址打开客户端，在同一来源连接 Gate 的 WebSocket |
| [browser-C06](https://github.com/enuquak/TGame/commit/bc417e3a2025fc6c2e52029c4900f1486fc659cc) | 在浏览器操作采集、交谈和攻击，核对背包、任务与怪物生命 |
| [browser-UIQ02](https://github.com/enuquak/TGame/commit/7adc07bbb112b42593d22d033e401fc9a307ca06) | 任务面板使用场景 NPC 名牌及物品目录的显示名，按稳定 ID 匹配触发器 |
