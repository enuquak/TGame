# 服务端击败怪物：双人观察、末击重投与场景重建

玩家在浏览器选中同场景的活怪，通过真实 Gate 向 Scene 提交普通攻击。验收以 Scene 回执和两名玩家各自的 AOI 视图为准。客户端只显示服务端返回的命中、血量和死亡，不在本地生成怪物、扣血或补死亡动画数据。

## 已有行为

代码基线为 TGame-entity-series 的 `7adc07b`。沿用[简单战斗与界面反馈](../plans/2026-12-06-scene-combat.md)的拆分。

| 已有提案 | 代码中的判定 |
| --- | --- |
| BAT01 攻击入口 | 已挂接的 `/play/scene` 连接提交 targetId、version、requestId。Gate 校验当前连接、入场版本和字段，从已登录会话取 Soul、场景与宿主，同一入场内将请求号绑定到目标和 sequence。SceneViewService 限定 GateSvr 对端，在逻辑线程检查 Soul 的场景成员资格、sceneId 和 visit version；Controller 非空时还检查 Gate 代际前缀。连接级授权在 Gate，Scene 的前缀检查粒度是 Gate 代际。 |
| BAT02 命中与 HP | SceneCombat 在结算当下取服务端坐标，活目标须为同实例可见怪物，曼哈顿距离不超过 AttackRange，上次成功攻击至今达到 AttackIntervalMilliseconds。成功时按 AttackDamage 扣血，下限为零。冷却以 Scene 单调时钟计；拒绝不消耗成功攻击的冷却。SceneVisit 按 sequence 重放已缓存的命中或拒绝，同序号换目标报冲突。SceneViewService 在可见活体快照中给出 hp/maxHp。 |
| BAT03 死亡 | 首次 HP 降至零，TakeHit 清除追逐目标，切回 Wait，刷新 terminal 可见性。原观察者可从各自的 revision 读到 dead、hp=0 的离场边，Gate 将其投影为 deaths 中的实体 ID；新快照不含该活体。重放末击可再次读到原 killed 回执；近距离以新请求攻击尸体返回 dead、hit=false。两者均不再扣血或生成离场边。 |

MonsterBehavior 由 SinglePoint 按配置周期驱动。活怪感知范围内优先追逐最近的可见玩家，等距按 Soul ID 排序；无目标时依出生配置巡逻、返家或等待。追逐会向目标邻格移动，死亡后 Tick 直接返回。本轮只需玩家击败怪物，不增加怪物反击、PvP 或掉落。

[既有 C06 记录](../../reviews/evidence/scene-gameplay/C06/events.jsonl)中，A 对同一苔角兽取得 12 → 8 → 4 → 0、cooldown 与最终 killed 回执，随后怪物从视野消失。这是单角色基线；下面的双观察者、竞争末击与重启需要单独取证。

## 哪些数据随重连保留

- **场景实例。** SceneMonster 的 X、Y、HP 和巡逻折返标志来自 `SceneSinglePoint.Properties.Monsters[Spawn.Key]`。CreateMonster 仅在缺少 HP 字段时填 MonsterMaxHp，已有零值保留。两个玩家读同一份怪物状态；断开玩家连接不重建 SinglePoint。
- **本次入场。** 保持 Gate 主会话和入场版本，只重挂场景连接，可沿用 requestId、sequence、回执与冷却。切场产生新版本，Gate 清空攻击映射；新入场按新 visit 处理。再次进入仍存活的同一 sceneId 时，以该实例当前快照为准。缺失历史边或首次订阅的客户端可直接看到怪物已缺席，无须补演死亡。
- **完整场景重启。** SceneSinglePoints.CloseAsync 销毁成员和入口；ConfiguredScenes 重新 Open 创建新 sceneId、SinglePoint 和居民实体，按配置出生，怪物满血。spawn key 可相同，实体 ID 会更新。属性协议的 persistent 标记说明字段可进入持久化表示；当前开场路径直接创建新属性对象，没有按旧实例从 Mongo 回读怪物的步骤。ZooKeeper 的场景登记和 Mongo 的玩家数据均不能作为怪物跨实例续档的证据。

## 后续小提案与实服验收（待执行）

各项独立提交，在前置项基础上验收。使用真实 ZooKeeper、MongoDB 和游戏进程；两名不同角色通过各自 Gate 会话进入同一 sceneId，记录各自的入场 version。保留两端原始请求／回执、带时间的视图和对应服务端日志；截图用于核对页面表现。

1. **BAT04 · 攻击入口与移动中的目标**（依赖 BAT01–02、现有 AI）。A、B 在 AOI 内辨认同一 targetId，记录怪物追逐时的位置变化。在可见但超距时出手，核对 out_of_range；走近后命中，立即以新请求再攻，核对 cooldown。分别用过期 version、已被替换的场景连接和其他实例的目标尝试攻击。拒绝前后用同一目标快照核对 HP；拒绝回执里的默认 hp=0 不能驱动界面死亡。
2. **BAT05 · 双观察者与唯一末击**（依赖 BAT03、BAT04）。A、B 保持目标可见，每次非致死命中后等双方快照显示相同 HP。留一击血量，等双方冷却结束，在范围内并发提交不同请求。按两人首次请求核对恰有一个 killed，另一人得到 dead；两端各记录同一怪物一次终态离场。赢家原样重投末击须返回相同序号和原回执；同请求号换目标须报冲突。用新号再攻近处尸体应拒绝。随后跨多个 AI tick 拉取视图，并在客户端重投较旧视图，确认无第二次死亡、移动或活体回显。
3. **BAT06 · 同实例重挂与完整重启**（依赖 BAT05）。先在半血时仅断开并重挂 A 的场景连接，核对 sceneId、version、targetId、HP 与 B 一致，重投上次命中不再扣血。击杀后重复重挂，核对当前快照中目标缺席。随后完整停止并重启该场景宿主，等待重新发布并让双方重新入场；以新 sceneId、新实体 ID 和同一出生配置对照满血初值。用旧版本或旧目标 ID 提交攻击须失败，新目标可以再次按配置击败。分别记录重挂前后与重启前后的标识，避免把同名宿主当成同一实例。

本轮实服结果由主代理在执行后记录。
