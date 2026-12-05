# 活世界事件协调点交接（WSP01）

同一 World 的场景 ID、入口 ID 和目录发布仍由原 SceneSvr 持有。既有 SceneEventRequest 经 Router 按入口 ID 调用。WSP01 可以将全场事件标记 EventTriggered 及其读写职责切至另一个 SceneSvr。目标通过 EntityManager 向 Router 登记独立的 SinglePoint 激活。调用方可以携带 expectedCoordinatorEpoch，拒绝在交接后执行旧请求。

## 管理操作

1. 在同一运行组启动 Router 与两个 SceneSvr。在受信服务器环境中沿用本轮的 TGAME_SERVER_CONFIG、运行目录和 ZooKeeper 凭据。从仓库根目录启动一次性 GMSvr 查询。它以自己的进程身份建立 Router 连接，输出 JSON 后退出。

       dotnet run --project code/server/app -- GMSvr coordinator MainWorld

2. 记录输出的 sceneId、entryId、epoch 和 host。将入口 ID 和世代代入交接命令。

       dotnet run --project code/server/app -- GMSvr coordinator MainWorld <entryId> <epoch> SceneSvr2

3. 再次查询。sceneId、entryId 相同，host 指向 SceneSvr2，epoch 递增，activationId 是远端登记的实体 ID。使用新的 epoch 和场景定义中的原宿主执行同一条命令即可回迁。在两个工作宿主之间调度时先回原宿主。
4. 目标探测失败时原宿主继续工作。安装或冻结回执不明时查询 pendingHost，此时事件请求返回 Unavailable。以相同入口和当前世代重试同一目标。安装阶段也可指定原宿主撤销，目标确认封禁该次安装世代后才恢复原写权。冻结阶段须从原工作宿主取回已确认的事件值。失去原工作进程代次时保留栅栏，需要外部恢复。
5. 管理调用只允许 GMSvr 经 Router 到锚点。工作宿主接受 Router 转交的锚点指令，并复核场景目录与世代。该操作沿用项目内部 peer 的身份信任模型。

## 短测与适用范围

运行 `dotnet run --project code/tests/engine -- --world-coordinator`。短测建立两个 SceneSvr、Router、GM 和 Gate 的处理节点，通过内存链路执行握手与 RPC。它覆盖无权限请求、错误目标、安装后的撤销、迟到的旧写入、稳定入口调用、回迁后事件值和远端激活回收。协调器驻留远端期间，玩家跨块移动、边界观察及并发采集仍走 WH 权威路径。

协调世代、冻结回执和事件状态均在活进程内存中。锚点继续执行入场、居民模拟、资源补货与结算、空间分块及 WH 租约调度。整场进程崩溃后的日志重放、协调器跨重启恢复、上述职责的迁移仍待实现。
