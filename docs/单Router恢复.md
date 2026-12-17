# 单 Router 的归属登记与恢复

本分支由 **RouterSvr1** 维护全服实体归属。宿主在逻辑线程上调用 `EntityManager.CreateAsync` 和 `DestroyAsync`。进程启动只建立基础设施，不创建业务实体。实体 RPC 转发、业务存档和宿主进程自身的实体恢复仍由后续工作处理。

## 审查入口

| 关注点 | 代码 |
| --- | --- |
| 启动顺序和停服 | [App 入口](../code/server/app/Program.cs) |
| 请求与写入 | [RouterEntityRegistry](../code/server/engine/router/RouterEntityRegistry.cs)、[RouterRegistrationWriter](../code/server/engine/router/RouterRegistrationWriter.cs) |
| 本地恢复与落盘 | [RouterJournal](../code/server/engine/router/RouterJournal.cs)、[归属表](../code/server/engine/router/RouterOwnershipTable.cs) |
| 进程发布与连接 | [ZooKeeperProxy](../code/server/engine/ZooKeeperProxy.cs)、[ServerNode](../code/server/engine/ServerNode.cs) |
| 宿主的创建、销毁与补发 | [EntityManager.Registration](../code/server/engine/entities/EntityManager.Registration.cs)、[协议](../code/server/engine/protocols/entity.proto) |
| 离线故障用例 | [RouterRecoveryChecks](../code/tests/engine/RouterRecoveryChecks.cs) |

## 固定实例编号的约束

[RouterOptions.Instance](../code/server/engine/configuration/ServerConfiguration.cs) 将归属服务固定为 `new ServerProcess(ProcessType.RouterSvr, 1)`。这里的 `1` 是 `ChannelId`。仅比较 `ProcessType.RouterSvr` 会同时匹配所有编号。

**补起时必须恢复 RouterSvr1，并复用本服组的数据目录。** `process.yaml` 的进程数量只决定初始启动数和首次连接门槛。即使仅连接 RouterSvr2 就能让宿主达到 `Ready`，RouterSvr2 也不会接管归属，创建和撤销仍在等待 RouterSvr1。

以后调整编号、自动补起、主备切换或多 Router 部署时，需一并检查唯一写入者和数据目录、App 绑定、ZK 发布及解析、`ServerNode.RouterLink` 的连接选择、宿主补发和就绪判断。

## 启动与恢复点

1. Router 在绑定 RPC 和监听前独占数据目录，加载快照，顺序回放后面的完整提交。首次使用空目录时恢复点为 `0`。只要沿用数据文件，正常重启也从文件恢复。
2. 监听成功后，Router 在创建 ZK 临时节点时一次写入地址和 `RecoveredOperationId`。节点数据为 UTF-8，两行之间是一个换行符。其他进程仍只写地址。运行期间提交操作不会重写节点。
3. 宿主从发现记录取得恢复点和节点的创建事务 ID（`czxid`），与本次握手成功的连接一起使用。相同 `czxid` 的重连只续发未确认请求。换了 `czxid` 才重新比较恢复点。
4. 进程维持现有的 `FirstLinks` 和 `Ready` 语义。Router 开始服务无需等待所有宿主回报。某个宿主保持沉默无法证明它已经处理了本次重启。

| 标识 | 用途 |
| --- | --- |
| `EntityId` | 宿主创建实体时生成的雪花 ID |
| `RegistrationId` | 宿主在 `CreateAsync` 里用 `idGenerator.GenId()` 为此次登记另取的雪花 ID。重试沿用原值，撤销必须匹配它和原宿主占号 |
| `OperationId` | Router 全局提交序号。一个有效批次刷盘一次、递增一次，批内各项共用一个提交位置。幂等请求返回当前已提交位置 |
| `RecoveredOperationId` | 这次启动完成文件恢复时的提交位置，在该临时节点存续期间固定 |

## 宿主与 Router 的登记协议

进程向 ZooKeeper 占号使用 `RegisterProcessAsync`。下表中的消息只处理实体归属，宿主身份取自已握手的连接。本地实体收到登记成功的回执后才由 `EntityManager.Activate` 放进活动表。

| 消息 | 方向和用途 |
| --- | --- |
| `ReqRegisterRouterEntity` | 宿主向 Router 登记一个实体 |
| `ReqCancelRegisterRouterEntity` | 宿主向 Router 撤销一次登记 |
| `ReqBatchChangeRouterEntities` | 宿主的发送循环使用此请求批量登记和撤销。清理本宿主全部登记时单独发一批 |
| `RspRouterEntityRegistration` | 以上请求共用的 RPC 响应体，放在 `RpcReply.Payload` 中，携带 `OperationId` |
| `RouterJournalEntry` | 只保存在 Router 本地文件中，记录宿主占号、操作号和实际生效的变更 |

`RouterEntityChange.ChangeType` 沿用旧 WAL 的字段号 3，登记为 0，撤销为 1。旧登记省略该字段时仍能正确读取。RPC 通过 Protobuf `Any` 中的消息全名分派，改名后需要一起更新宿主和 Router。

## 宿主如何决定发什么

假设宿主 A 收到登记回执 100，宿主 B 的下一次提交为 101，A 的撤销回执为 102。

| Router 恢复点 | A 的状态 | A 的动作 |
| --- | --- | --- |
| 101 | 最近只确认过 100，没有待确认操作 | 静默。多出的 101 属于其他宿主 |
| 102 | 已确认到 102，没有待确认操作 | 静默 |
| 101 | 已确认 102，历史仍覆盖 101 | 只补发撤销 |
| 100 | 最近只确认过 100，宕机期间已本地销毁 | 仍补发待确认的撤销 |
| 低于 A 已淘汰的历史位置 | 无法完整推导差量 | 仅清理 A 本次占号的旧归属，再分批登记 A 的活动实体。即使活动表为空也要清理 |

已确认历史按宿主保留，操作号允许跳号。撤销和未确认的创建单独排队，不随历史淘汰。新恢复点之前的操作不重放，之后的操作按原序插到待确认队列前。已销毁实体跳过旧登记，保留撤销。全量重建期间该宿主尚未重登的实体暂时查不到，其他宿主不受清理影响。

正常重启会回放完整 WAL，确认过的操作通常都在恢复点以内。假设宿主只保留两条已确认变更，依次收到 101、102、103 三个单项回执，101 已被淘汰。如果从旧备份恢复到 101，宿主能补发 102 和 103。如果只恢复到 100，宿主已经无法知道 101 是否撤销了某个旧实体，需要先清理自己这次占号下的归属，再按当前活动表重新登记。默认容量 4096 按变更项计算，一个批次可以占用多项。

创建在收到确认后才进入本地活动表。断线时可以排队并通过调用方的取消令牌结束等待。取消已发出的创建时，宿主用原登记号补撤销。销毁会先移出活动表，调用方取消等待后，宿主仍保留撤销。宿主自身重启会失去内存队列，Router 查归属时用 ZK 当前快照校验原宿主的占号，过期归属不能被同名新进程继承。

## 写入线程与后台快照

宿主逻辑线程维护实体和重试队列，异步等待 Router 应答。Router 连接处理函数将请求交给 `RouterRegistrationWriter`，第一条请求到达时启动一条专用线程。登记校验、WAL 追加和刷盘、更新在线归属、分配操作号都按队列顺序执行。查询发现宿主已经失效时也会写入撤销日志，因此查询走同一队列。排队时被取消的请求跳过执行。已经开始写入的请求即使丢失回执，宿主也可以用原登记号重试。

1. 每个有效批次写入当前日志并刷盘后才能确认。距上次切段达到 `snapshotInterval` 时，写入线程在锁内切换到新日志，把切段位置和当时的只读 ZK 进程快照交给后台任务。
2. 例如在操作 100000 处切段，后续提交从 100001 起写入 `ownership.100000.wal`。后台仅回放上一份快照和已封存的日志段，在独立归属表中过滤失效宿主。它不读取正在追加的日志，也不复制在线归属表。
3. 后台写入临时文件、刷盘并在同目录原子替换快照，之后删除已合并的日志段。最后分批核对失效登记，只有宿主占号和登记号都未变化的在线记录才会被清理。
4. 同时只运行一个合并任务。合并期间再次达到阈值时，后续写入继续使用当前段，任务结束后的下一次有效提交再触发切段。正常停服会等后台工作结束，再释放目录锁。

查询和写入无需等待整份快照生成。单个批次同步刷盘或切段耗时较长时，后续请求会排队，宿主逻辑线程和 Router 的连接处理线程可以继续调度。后台回放需要额外内存和磁盘带宽，实际延迟取决于负载和存储设备。

## 文件与故障边界

- [ops.yaml](../code/server/config/ops.yaml) 的 `router.dataDirectory` 相对进程工作目录解析，默认目录为 `.local/router/test`。各服组独立配置。备份和恢复要保留同一时点的 `ownership.bin` 和所有 `ownership.N.wal`。升级时仍可读取旧版 `ownership.bin` 末尾已有的提交。
- 替换前崩溃时，从旧快照回放封存段和当前段。替换后清理未完成时，按新快照位置跳过已合并的旧段。临时文件不参与恢复。
- 启动时逐帧校验长度及 SHA-256。只允许修复当前日志末尾未写完的帧。快照或封存段缺损、完整帧校验失败、日志断档都会阻止发布。
- 运行期存储故障只记录错误日志并向控制台报警，不触发进程停服。ZooKeeper 会话失效仍按原规则停服。
- WAL 写入或刷盘失败时记录 `ROUTER_WAL_WRITE_FAILED`，失败批次返回 `Unavailable`，不修改在线归属和操作号。宿主保留原登记号重试。Router 再次确认请求前先截掉未确认的尾帧并刷盘，清理失败仍返回 `Unavailable`。已经生效且宿主仍有效的登记可以查询。连续失败只报警一次，写入成功后再次失败会重新报警。
- 切段或快照合并失败时记录 `ROUTER_SNAPSHOT_FAILED`。已刷盘的批次正常返回成功。新日志段无法创建时继续追加原段，后台快照失败时保留恢复所需的 WAL。后续提交满足切段条件时再尝试生成快照。
- 单机文件方案要求相同的服组和连续的提交历史。磁盘损坏、跨服组拷贝、任意回滚后复用操作号都超出保证范围。例如宿主错过了一次旧备份恢复，后续其他宿主写入覆盖了原操作号范围，再次重启时单个数字不能识别分叉。
- 各进程需使用相同版本的节点格式和登记回执。旧程序无法读取新增的独立日志段。

## 负载与验证

每个宿主同时只发一批。默认每批最多 128 项，保留最近 4096 项已确认变更，最多 1024 个待创建实体。拨号前随机错开 0 至 499 毫秒。Router 最多接纳 16 个执行中或等待写入的请求，超限返回 `ResourceExhausted`，宿主等待 250 毫秒再加随机延迟后重试。参数均在 `router` 节。

恢复点已覆盖且没有待确认项的宿主不会发登记、查询或完成确认 RPC。ZK 发现和连接握手仍然有成本。百万进程和 5 秒恢复属于容量规划，离线用例无法证明该指标。实际耗时还包括旧会话失效、调度补起、读盘、发现、重连和差量落盘。

在仓库根目录执行以下短检查，无需外部 ZooKeeper。

```powershell
dotnet build code/tests/engine/TGame.EngineTests.csproj
dotnet ./build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll --router-recovery
dotnet ./build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll --router-ownership
```
