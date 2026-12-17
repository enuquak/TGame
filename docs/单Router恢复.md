# 单 Router 的归属登记与恢复

本分支由 **RouterSvr1** 维护全服实体归属。宿主在逻辑线程上调用 `EntityManager.CreateAsync` 和 `DestroyAsync`。进程启动只建立基础设施，不创建业务实体。实体 RPC 转发、业务存档和宿主进程自身的实体恢复仍由后续工作处理。

## 审查入口

| 关注点 | 代码 |
| --- | --- |
| 启动顺序和停服 | [App 入口](../code/server/app/Program.cs) |
| 本地恢复与落盘 | [RouterJournal](../code/server/engine/entities/RouterJournal.cs)、[归属管理](../code/server/engine/entities/EntityRouterRegistryManager.cs) |
| 进程发布与连接 | [ZooKeeperProxy](../code/server/engine/ZooKeeperProxy.cs)、[ServerNode](../code/server/engine/ServerNode.cs) |
| 宿主的创建、销毁与补发 | [EntityManager.Registration](../code/server/engine/entities/EntityManager.Registration.cs)、[协议](../code/server/engine/protocols/entity.proto) |
| 离线故障用例 | [RouterRecoveryChecks](../code/tests/engine/RouterRecoveryChecks.cs) |

## 启动与恢复点

1. Router 在绑定 RPC 和监听前独占数据目录，加载快照，顺序回放后面的完整提交。首次使用空目录时恢复点为 `0`。只要沿用数据文件，正常重启也从文件恢复。
2. 监听成功后，Router 在创建 ZK 临时节点时一次写入地址和 `RecoveredOperationId`。节点数据为 UTF-8，两行之间是一个换行符。其他进程仍只写地址。运行期间提交操作不会重写节点。
3. 宿主从发现记录取得恢复点和节点的创建事务 ID（`czxid`），与本次握手成功的连接一起使用。相同 `czxid` 的重连只续发未确认请求。换了 `czxid` 才重新比较恢复点。
4. 进程维持现有的 `FirstLinks` 和 `Ready` 语义。Router 开始服务无需等待所有宿主回报。某个宿主保持沉默无法证明它已经处理了本次重启。

| 标识 | 用途 |
| --- | --- |
| `EntityId` | 宿主创建实体时生成的雪花 ID |
| `RegistrationId` | 一次登记生命周期。重试沿用原值，撤销必须匹配它和原宿主占号 |
| `OperationId` | Router 全局提交序号。一个有效批次刷盘一次、递增一次，批内各项共用一个提交位置。幂等请求返回当前已提交位置 |
| `RecoveredOperationId` | 这次启动完成文件恢复时的提交位置，在该临时节点存续期间固定 |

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

创建在收到确认后才进入本地活动表。断线时可以排队并通过调用方的取消令牌结束等待。取消已发出的创建时，宿主用原登记号补撤销。销毁会先移出活动表，调用方取消等待后，宿主仍保留撤销。宿主自身重启会失去内存队列，Router 查归属时用 ZK 当前快照校验原宿主的占号，过期归属不能被同名新进程继承。

## 文件与故障边界

- [ops.yaml](../code/server/config/ops.yaml) 的 `router.dataDirectory` 相对进程工作目录解析。默认文件为 `.local/router/test/ownership.bin`，跨启动轮次保留。同一服组补起必须复用同一目录，不同服组分别配置。临时文件和锁文件均在此目录。
- 快照和追加日志共用一个文件。每帧校验长度及 SHA-256，日志提交号必须连续。末尾未写完的追加帧可以截断。快照不完整、完整帧校验失败或日志断档都会阻止发布。写入失败会使 Router 停服，宿主保留未确认请求。
- 每 `snapshotInterval` 个有效批次在归属表锁内生成一次新快照，写完并刷盘后在同目录替换。快照期间写入需等待。快照清理当前 ZK 进程快照中已失效的宿主。
- 单机文件方案要求相同的服组和连续的提交历史。磁盘损坏、跨服组拷贝、任意回滚后复用操作号都超出保证范围。例如宿主错过了一次旧备份恢复，后续其他宿主写入覆盖了原操作号范围，再次重启时单个数字不能识别分叉。
- 各进程需使用相同版本的节点格式和登记回执。配置仍允许发现额外的 RouterSvr 实例，只有 RouterSvr1 处理归属，额外实例不会接管。

## 负载与验证

每个宿主同时只发一批。默认每批最多 128 项，保留最近 4096 项已确认变更，最多 1024 个待创建实体。拨号前随机错开 0 至 499 毫秒。Router 最多接纳 16 个执行中或等待写入的请求，超限返回 `ResourceExhausted`，宿主等待 250 毫秒再加随机延迟后重试。参数均在 `router` 节。

恢复点已覆盖且没有待确认项的宿主不会发登记、查询或完成确认 RPC。ZK 发现和连接握手仍然有成本。百万进程和 5 秒恢复属于容量规划，离线用例无法证明该指标。实际耗时还包括旧会话失效、调度补起、读盘、发现、重连和差量落盘。

在仓库根目录执行以下短检查，无需外部 ZooKeeper。

```powershell
dotnet build code/tests/engine/TGame.EngineTests.csproj
dotnet ./build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll --router-recovery
dotnet ./build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll --router-ownership
```
