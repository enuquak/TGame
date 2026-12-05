# TGame 游戏系统逐项评审

可运行的累计代码位于 [client-UIQ04](https://github.com/enuquak/TGame/tree/client-UIQ04)。本批 56 项各自占一个远端分支、一个提交。点表中提案号即可查看它相对上一提交的差异。实体线程 E01–E25、场景、AOI、登录、客户端及基础玩法的 83 项另有逐项索引。[前一批评审清单](scene-gameplay.md)

## 从哪一条链路开始看

| 目标 | 可以实际操作的内容 |
| --- | --- |
| 客户端与战斗 | 注册、建角、登录，WASD 移动，进入或退出副本。NPC 可交谈，树、草、鱼可采集入包，事件推进任务。怪物按行为树和网格寻路，服务端确认攻击、生命、死亡、换波和通关。 |
| 内容制作 | 一套本机网页制作台提供怪物模板、技能、任务、世界资源、副本编排、等级表和剧情七个入口。保存时验证整套配置。新启动的服务使用保存的 YAML。 |
| 大世界 | World 按居民数和持续采样窗口自动拆并。跨 SceneSvr 的移动、边界视野和采集已有实服回执。Dungeon 默认私有、单宿主，可断线续玩、退出、重新挑战。 |
| 玩家系统 | 好友申请与确认、公会建会和会长移交，私聊、场景及公会聊天，离线信件和物品附件，游戏币一口价挂单。 |
| 活动和排行榜 | 首个样例为限时采鱼。已入包的采集结算计分，可查看本人和其他玩家的名次，到点封榜后通过游戏内邮件发放分档奖励。 |

## 运行与证据

从仓库根目录先用 `dotnet publish code/client/app/TGame.Client.csproj -c Debug` 发布客户端，然后执行 `tools/scripts/StartAll.bat`，游戏地址在 GateSvr 的 `BROWSER_LISTEN` 日志中。MongoDB 凭据由运行环境提供。制作台用 `dotnet run --project tools/content-studio` 启动，控制台会打印本机地址。指定 `--config` 可以编辑独立环境。指定 `--published <quests.yaml>` 可以与已发布的任务定义做存档兼容检查。

- 桌面与窄屏实测了树、草、鱼的直接点选、WASD 移动和副本往返。相邻资源名牌均可辨认。[地图画面与点选回执](live-client-layout.md)
- 正式服务连接云端 ZooKeeper、MongoDB，停机时释放临时节点，重启后角色和背包可恢复。[部署及重启记录](live-deployment.md)
- 制作台创建 13 HP 怪物和两波副本，两个真实客户端逐波击败怪物并看到死亡动画。剧情中途重登后继续播放。[从制作到实服通关](live-authoring.md) · [七类工具与实际预演](content-studio.md)
- 三角色在两台 SceneSvr 之间互见，两个角色争抢最后一份鱼只有一个结算。冷却后自动归并。全场事件 SinglePoint 的世代实测从 1 变为 2，再回迁到 3，世界和逻辑入口 ID 保持稳定。[大世界实测](live-world.md)
- 离线收信、聊天隔离、会长移交、抢单、实际封榜及邮件领奖已用三角色场景验证。含 390 像素宽视口回读。[社交交易与结榜](live-social.md)

## 本批单项代码

| 单项差异 | 远端分支 | 变更 |
| --- | --- | --- |
| [D01](https://github.com/enuquak/TGame/commit/022daca9510f6e3ca624b12f211301361c0b4416) | `deploy-D01` | 修复正式启动器动态加载配置类型 |
| [MON01](https://github.com/enuquak/TGame/commit/ee6edf4891ad4620355d4e9dde118f3142e4d773) | `entity-MON01` | 按怪物模板生成居民并结算权威生命 |
| [TAB01](https://github.com/enuquak/TGame/commit/b0413b6470a9864c774505d5b4ff5e1de226223c) | `tables-TAB01` | 加载并校验角色等级策划表 |
| [TAB02](https://github.com/enuquak/TGame/commit/9b81de82be3cc77c8c79807b9bf7d35ebaf2c2ac) | `tables-TAB02` | 按采集结算升级并将角色基础攻击同步给 Soul |
| [DUN01](https://github.com/enuquak/TGame/commit/023e0490edae45422a3be71604ac4f60e8545ed8) | `dungeon-DUN01` | 按波登记怪物并向场内玩家同步通关 |
| [STORY01](https://github.com/enuquak/TGame/commit/97f14254dd4a429de247fc130c94f419fa0b2e03) | `story-STORY01` | 根据已确认的怪物击杀持久推进角色剧情 |
| [ANIM01](https://github.com/enuquak/TGame/commit/d2e7dbdee7b834ff87f82b78814f27d396ff9766) | `animation-ANIM01` | 用权威移动命中和剧情节点驱动角色动画 |
| [ST01](https://github.com/enuquak/TGame/commit/af167b1a041728f37ae2886446ef4fa6c9a7b3d0) | `editors-ST01` | 建立具有版本校验和原子保存的本机内容制作台 |
| [EE01](https://github.com/enuquak/TGame/commit/db3cc30aefcf9a9c3ec0e0eeaf87423642ed5110) | `editors-EE01` | 在实体编辑器制作怪物模板 |
| [DE01](https://github.com/enuquak/TGame/commit/5486cffe5e432215a119fc5af8859254085fcfcf) | `editors-DE01` | 在副本编辑器编排波次和出生点 |
| [TE01](https://github.com/enuquak/TGame/commit/3c269f9b4ad3a77685f1e31087bd8cbfe72eba5b) | `editors-TE01` | 在等级表格编辑器批量编辑并校验数值 |
| [STED01](https://github.com/enuquak/TGame/commit/7bee38304581a85e51e9e27fa257919f9607909b) | `editors-STED01` | 编辑剧情步骤并预览演出 |
| [MAIL01](https://github.com/enuquak/TGame/commit/a971cfa18ca3af63c0ce5c90c8af59dfbfdbceac) | `mail-MAIL01` | 持久保存玩家离线邮件与系统附件 |
| [MAIL02](https://github.com/enuquak/TGame/commit/2de31901827c98531db79838c7fcd3f8ca3905f4) | `mail-MAIL02` | 按邮件收据原子领取角色背包附件 |
| [MAIL03](https://github.com/enuquak/TGame/commit/ac60cdd9d0e507ecbed190f161b1ae5275db6da1) | `mail-MAIL03` | 在角色面板收发信件并领取附件 |
| [DUN02](https://github.com/enuquak/TGame/commit/f05ad89023480cc52c6c0cf9ddf7943b36d3f66c) | `dungeon-DUN02` | 从场景 SinglePoint 快照恢复波次和在场怪物 |
| [DUN03](https://github.com/enuquak/TGame/commit/10ed5189854ebb67ca255ffbaa81cba993fef77b) | `dungeon-DUN03` | 创建独立挑战并支持断线续玩和重新挑战 |
| [SKED01](https://github.com/enuquak/TGame/commit/7291505ed53e3b2a07ede0246c3543028caaac7e) | `editors-SKED01` | 列出普通近战的稳定定义和数值来源 |
| [SKED02](https://github.com/enuquak/TGame/commit/31e07f6aef1f8bfe21789b980fadc1a6676e31ff) | `editors-SKED02` | 预览配置差异并保留技能参数的源注释 |
| [SKED03](https://github.com/enuquak/TGame/commit/65ebf894d429cb7073ac43cfe5278879572d19ff) | `editors-SKED03` | 在场景运行时预演技能命中和重复末击 |
| [QED01](https://github.com/enuquak/TGame/commit/5dbae4c52318897cdf3248b7e44b1cd1604fc0bf) | `editors-QED01` | 用任务编辑器维护目标引用和步骤顺序 |
| [QED02](https://github.com/enuquak/TGame/commit/5dd795ea210c931abca15e125753e0d890cd4bce) | `editors-QED02` | 使用 Player 结算预演真实任务事件 |
| [QED03](https://github.com/enuquak/TGame/commit/8b66b2248c68f0f07c9f55619ef7a2b989e4a9f4) | `editors-QED03` | 校验发布任务定义与已有角色进度的兼容性 |
| [QED04](https://github.com/enuquak/TGame/commit/b5467a8999b40e84cc466f29200819746f6a88c6) | `editors-QED04` | 导出和保存可评审的任务草稿 |
| [WRED02](https://github.com/enuquak/TGame/commit/9e9732c4dcdec4f46c01fbf8660405e89aac39de) | `world-editor-WRED02` | 编译世界资源布局并校验稳定放置 ID |
| [WRED03](https://github.com/enuquak/TGame/commit/8fa85adca3e562f34e2d97b35302d8cb7655bd95) | `world-editor-WRED03` | 在地图编辑器布置资源并预演补给周期 |
| [WRED04](https://github.com/enuquak/TGame/commit/3748130a267aa58a740b67401a14203c24cca5e3) | `world-editor-WRED04` | 发布不可变地图版本并用场景库存验收 |
| [WP01](https://github.com/enuquak/TGame/commit/e4a52a6578e659594b4120a3ca497bd1c279f111) | `world-WP01` | 配置大世界热拆冷并的阈值和容量 |
| [WP02](https://github.com/enuquak/TGame/commit/1a4ed4b2204cba75eb582cb9726d9f9d1e38c81e) | `world-WP02` | 按动态分块索引居民并处理边界 AOI |
| [WP03](https://github.com/enuquak/TGame/commit/2e561a2af8deaa365e2f83088fd0aaa81635405b) | `world-WP03` | 按场景实测负载自动拆并并记录拓扑变化 |
| [WP04](https://github.com/enuquak/TGame/commit/52f3ede717439161697448cd1f1137ffab31024d) | `world-WP04` | 验证负坐标边界、滞回和容量门槛 |
| [WH01](https://github.com/enuquak/TGame/commit/7d1208aa9608c3dc3307b4a4f6c9cbf8b9287f35) | `world-WH01` | 实现带世代栅栏的跨宿主分块协议 |
| [WH02](https://github.com/enuquak/TGame/commit/8b90a2c04ae04c8a967f6304179e667fe6e97742) | `world-WH02` | 按权威宿主管理移动、采集和边界观察 |
| [WH03](https://github.com/enuquak/TGame/commit/36e4d9d07c449f7f141d1fac70f43de3e4a416aa) | `world-WH03` | 核验交接容量与跨 SceneSvr 资源竞争 |
| [FR01](https://github.com/enuquak/TGame/commit/e0ce5fa970a3cd9699a9c58f20237a265e41a440) | `friends-FR01` | 按角色对唯一处理离线申请与好友关系 |
| [FR02](https://github.com/enuquak/TGame/commit/8fbf07899aa88cba5cad58ad177ce543d32d3ff2) | `friends-FR02` | 在客户端确认和管理好友 |
| [GU01](https://github.com/enuquak/TGame/commit/4e160f8ccffda8cbcc01f1bfd965d6bfaa06dc9a) | `guild-GU01` | 持久保存公会并保证唯一会籍 |
| [GU02](https://github.com/enuquak/TGame/commit/287bfa8ee2c9e7c53b88b2fd0d476632b5bfb809) | `guild-GU02` | 移交会长并按权限办理离会 |
| [GU03](https://github.com/enuquak/TGame/commit/f5489441f88c615a7e3ee49cd702de3552ac8943) | `guild-GU03` | 将公会管理接入角色客户端 |
| [CH01](https://github.com/enuquak/TGame/commit/90c084874747b3ae1d6e6252a7d88228d621bd4c) | `chat-CH01` | 按私聊、场景和公会范围持久投递聊天 |
| [CH02](https://github.com/enuquak/TGame/commit/01f553eff8b258d06d16de455bc07402a6e73f72) | `chat-CH02` | 在客户端收发频道消息与私聊 |
| [EX01](https://github.com/enuquak/TGame/commit/727eb1c445e7d07fd88b547667428e7022cc7434) | `market-EX01` | 托管交易物品和游戏币并记录角色资产收据 |
| [EX02](https://github.com/enuquak/TGame/commit/aacf372b94cbb8bda186e175f0e1bb1b12225289) | `market-EX02` | 串行裁定购买和撤单并恢复未完成交付 |
| [EX03](https://github.com/enuquak/TGame/commit/9c526d8357b54e047eafdc215aec23f30b3d78d3) | `market-EX03` | 在浏览器交易所浏览挂单并完成买卖 |
| [ACT01](https://github.com/enuquak/TGame/commit/dfe3cbe666156d86ab13b5951abba7d557378e47) | `activity-ACT01` | 加载有 UTC 时窗的活动期号和奖励表 |
| [ACT02](https://github.com/enuquak/TGame/commit/f1f702b3fb26dc72e93a0f3f133eef3e5ecf9908) | `activity-ACT02` | 从已确认采集收据幂等计算赛季积分 |
| [RANK01](https://github.com/enuquak/TGame/commit/d6282f057ad3632cfe164308bbc01f7e8bade0ae) | `ranking-RANK01` | 按分数和达分顺序查询个人名次和分页 |
| [RANK02](https://github.com/enuquak/TGame/commit/5165f128ed6d0e0deff07e9e82b91916378ad70d) | `ranking-RANK02` | 在截止时冻结排行并保留可重复核对的名次 |
| [ACT03](https://github.com/enuquak/TGame/commit/4f1f3f8d677ec5de453394618e04ca11343f6d4d) | `activity-ACT03` | 从冻结榜幂等补发游戏内奖励邮件 |
| [RANK03](https://github.com/enuquak/TGame/commit/c50de1651a8f69e85da0e6380ad2d5ba0e4b155e) | `ranking-RANK03` | 在角色面板查看活动、个人积分和分期排行榜 |
| [GU04](https://github.com/enuquak/TGame/commit/d9ee4af6ab13c265e96884c3735e161b3e109e72) | `guild-GU04` | 按部署配置隔离公会存储和聊天会籍 |
| [WSP01](https://github.com/enuquak/TGame/commit/dbfaee91f745fdef623d521d375209daf5facb90) | `world-WSP01` | 在两个 SceneSvr 间移交全场事件 SinglePoint |
| [WH04](https://github.com/enuquak/TGame/commit/b084224803938883898ce63ffaf47f777c475d15) | `world-WH04` | 在分块工作进程重启后恢复归属并重放在途采集 |
| [UIQ03](https://github.com/enuquak/TGame/commit/69b2bdd156fafe62edff5032d7af420b960e2ccb) | `client-UIQ03` | 提高交易所与公会正文对比度并适配窄屏 |
| [STORY02](https://github.com/enuquak/TGame/commit/577d7638becb52573ef193c9a1d20f3959666a17) | `story-STORY02` | 依据权威击杀所在场景触发剧情并区分同名怪物 |
| [UIQ04](https://github.com/enuquak/TGame/commit/48168493553cacc6b7ba08611cacb472a4294f77) | `client-UIQ04` | 分开场景格距与精灵大小并保持窄屏可点选 |

WRED01 是地图资源工作流的设计提交，WRED02 起交付编译器、地图编辑和发布。同一组设计稿还包括世界分块、技能、任务、副本、等级表、剧情、邮件、好友、公会、聊天、交易、活动及排行榜。[WRED01 差异](https://github.com/enuquak/TGame/commit/62cfa1d59606) · [提案目录](../superpowers/plans)

## 当前边界

主场景和副本之间的 PlayerSoul 切换采用同宿主方案 L01。X01–X04 对应把两个完整场景放到不同宿主后的固定 Soul 交接，仍是备选设计。大世界内部的跨宿主分块已经实现。首版分块按居民密度评估，未纳入 CPU 或队列延迟。NPC 和怪物模拟需要本机写权，必要时会取回相应分块。

可单独迁走的是全场事件协调权。工作块进程以新代次重新注册且原锚点仍存活时，WH04 可在原世界取回块，按原请求和结算号重放未知采集。该故障场景通过双 peer 处理器短测。整个锚点丢失后的世界拓扑、在途操作和居民模拟尚无跨重启的完整恢复记录。角色存档、订单、排名与奖励邮件各自使用已验收的 Mongo 持久化流程。
