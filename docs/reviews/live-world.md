# 两个 SceneSvr 的大世界自动切块验收

2026-12-06，使用九个正式进程、云端 ZooKeeper 和 MongoDB。两个 SceneSvr 通过 Router 上已有的连接协作，三名浏览器玩家进入同一个 MainWorld。该隔离样例有五个静态居民，持续八个居民触发拆分，降至七个居民满足合并门槛。

| 阶段 | 实际观测 |
| --- | --- |
| 拆分前 | 世界实例 122788356697370624 位于 SceneSvr1，初始块 1，权威世代 1。 |
| 03:57:27 拆分 | 修订 2 把块 1 替换成块 2 与块 3。A 在 x = −1，由 SceneSvr1 管理；B 在 x = 1，由 SceneSvr2 以世代 2 管理。A、B 和 C 的权威视野都包含其余两人和同一个鱼群实体。 |
| 最后一份库存 | 边界两侧的 A、B 同时采集。A 拿到一份鱼，B 收到 ResourceExhausted。C 旁观，三人背包增量分别为 1、0、0。 |
| 03:57:33 合并 | 修订 3 将两个子块合成块 4。A、B 仍处于原世界，入场版本和角色身份沿用；资源继续耗尽，鱼的合计仍为一份。 |
| 副本 | 独立的 Dungeon 快照没有世界分块的宿主、块号或世代。 |

完整的两台进程就绪记录、逐角色坐标、块宿主、世代、视野、扣库存及入包回执可逐项复核。[实服观测](evidence/live-game/world-partitions.json)

另一次九进程联调使用常驻 GMSvr1 以外的临时 GMSvr2，通过 Router 移交全场事件的 SinglePoint。世界 ID `122792880518475776` 和入口 ID `122792880531058689` 在五次操作中相同。初查在 SceneSvr1，迁到 SceneSvr2 后可查到独立激活 ID，再回迁至 SceneSvr1，世代依次为 1、2、3。两地的居民模拟持续运行。工作进程和锚点同时丢失后的整场恢复仍需持久化恢复记录。[查询和交接记录](evidence/live-game/world-coordinator.json)

网易公开文本 CN112245932A 的第 [0050] 段提及 MobileServer，权利要求描述了按位置把资源点分组管理。这里的拆并门槛、世代栅栏、跨块 AOI 与结算验证属于 TGame 实现。[网易申请公布原件](https://patentimages.storage.googleapis.com/f2/cd/bd/00b8c53280b5ee/CN112245932A.pdf#page=7)
