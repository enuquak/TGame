# TGame

TGame 是一个 C# 联机游戏引擎项目。桌面客户端采用 Godot .NET，首个可玩场景为河湾小镇。浏览器客户端保留作服务器功能验证。

当前玩家入口与进程关系见[服务器架构与进程拓扑](code/agents/服务器架构与进程拓扑.md)。[实体系统规划](#第二阶段实体系统规划)保留 E01–E25 的提案范围与后续设想。

## 项目文件结构

目录职责见 [项目文件结构](docs/项目文件结构.md)。Codex 日常开发可打开 `code/`；项目工具位于 `tools/`，策划源文件位于 `design/`。

逐文件说明见 [全项目手写源码详解](docs/代码详解/README.md)。按当前结构阅读代码请从 [代码 Review 路径](docs/代码Review路径.md) 开始；历史阅读确认与准备步骤见 [代码 Review 进度](docs/代码Review进度.md)，历史验证范围见 [2026-11-17 完整测试记录](docs/2026-11-17完整测试记录.md)。

## VS Code 开发

使用 VS Code 打开仓库根目录，并安装 C# 与 C# Dev Kit 扩展。工作区默认加载 [TGame.slnx](TGame.slnx)，仅包含正式的源码、测试与工具工程，避免自动发现 `build/` 下的临时测试副本。新增正式工程时，通过 `dotnet sln TGame.slnx add <工程路径>` 加入解决方案。

若更新 .NET SDK 后出现 `CS0518`（连 `System.Object` 都无法识别），先执行 `dotnet build TGame.slnx` 检查真实编译结果；编译通过时，在命令面板执行 `Developer: Reload Window`，让 C# 扩展重新加载 SDK 和工程引用。

## 查看提交差异

在 GitHub 切换到事项分支后，打开 **Commits** 并选择某次提交，即可查看该次提交的文件增删。要查看分支尚未合入 `main` 的全部改动，使用 **Compare**，将 `base` 设为 `main`，`compare` 设为事项分支。分支合并后，单次提交的 diff 仍可查看。

## 启动 Godot 桌面客户端

Windows 使用 [Godot 4.7.2 .NET](https://godotengine.org/download/archive/4.7.2-stable/)、.NET 10 SDK 和 PowerShell 7。把包含控制台程序和 `GodotSharp` 的解压目录放在仓库的 `.local/Godot/`，或用环境变量 `TGAME_GODOT` 指定控制台程序的完整路径。

双击 [Start-Client.bat](tools/scripts/Start-Client.bat) 使用内存试玩。传入 `-Mongo` 和本机 `mongod.exe` 路径可开启完整试玩，包括好友、公会、交易、邮件和活动榜。两种试玩都会随首个客户端退出而清空数据。请使用临时账号。使用持久化存档时，先启动服务器，再把 GateSvr 的 `BROWSER_LISTEN` 地址传给 `-Gate` 或环境变量 `TGAME_GATE`。

```powershell
.\tools\scripts\Start-Client.bat
.\tools\scripts\Start-Client.bat -Mongo 'C:\Program Files\MongoDB\Server\8.3\bin\mongod.exe'
.\tools\scripts\Start-Client.bat -Gate 'http://127.0.0.1:<本轮端口>/'
```

编辑器入口是 [project.godot](code/client/godot/project.godot)。按 WASD 移动，用 E 或鼠标互动，J 打开手册，B 查看背包，F 打开菜圃，C 组队聊天。详见 [完整试玩与评审顺序](docs/Godot完整迁移.md) 和 [首轮分层说明](docs/Godot客户端评审.md)。

## 打开浏览器调试客户端

从仓库根目录执行以下命令。首次启动前，按下节准备 ZooKeeper 和 MongoDB 连接，并为 DBMgr 配置 `TGAME_DBMGR_MONGO_PASSWORD`。

```powershell
dotnet publish code/client/app/TGame.Client.csproj -c Debug -p:PublishTrimmed=false -p:WasmBuildNative=false
.\tools\scripts\StartAll.bat
```

等 GateSvr 的日志出现 `PROCESS_READY`，在同一实例的 `BROWSER_LISTEN` 记录中复制 `detail` 的地址，例如 `http://127.0.0.1:<本轮端口>/`，直接在本机浏览器打开。首页、WASM、`/play/main` 和 `/play/scene` 使用同一 HTTP/1 端口。每个进程的 `LISTEN` 记录及 ZooKeeper 发布的地址均指向内部 HTTP/2 LinkService。两个端口都由系统分配，可并行启动多个 GateSvr。GateSvr 只从仓库下的 `build/publish/TGame.Client/debug/wwwroot` 提供客户端文件；客户端尚未发布时首页返回 503，发布后重启 GateSvr 即可。其他进程可独立启动。

## 独立起停脚本

服务器可以完全通过项目脚本运行，无需打开或编译服务器控制台。新工作区先执行 `dotnet restore code/server/engine/TGame.Server.Engine.csproj` 准备 YAML 依赖。运行 `tools/scripts/Start-EnvironmentTunnel.bat`，确保 ZooKeeper 可达；然后双击以下 BAT，或在仓库根目录执行：

```powershell
.\tools\scripts\StartAll.bat                 # 按 process.yaml 的数量启动各类型实例
.\tools\scripts\StartRouterSvr.bat           # 新增一个 RouterSvr 进程
.\tools\scripts\StartSceneSvr.bat            # 新增一个 SceneSvr 进程
.\tools\scripts\StopAll.bat                  # 正常停止，默认等待 10 秒
.\tools\scripts\KillAll.bat                  # 强制结束脚本管理的当前进程组
```

每种类型保留独立的 `Start<进程类型>.bat` 入口，由 `Run-ServerScript.bat` 从文件名提取类型，统一调用 `Manage-Servers.ps1`。自动化可直接运行 `pwsh -NoProfile -File tools/scripts/powershell/Manage-Servers.ps1 -Action Start -ProcessType SceneSvr`，加 `-Slot 2` 可指定启动槽位。

`StartAll` 按 [server.yaml](code/server/config/server.yaml) 及 include 的 `processes` 启动。新运行组默认只编译服务器 App，`-NoBuild` 使用已有产物。已有进程组继续使用本轮可执行文件，重复 `StartAll` 只补齐缺失槽位，单类型入口默认每次新增一个实例。

进程类型统一以 `Svr` 结尾。脚本和控制台均按启动槽位生成 `LoginSvr1.exe` 这类可执行文件名；实际实例编号由 ZooKeeper 分配，可能与启动槽位不同。旧类型名和旧脚本入口不再支持，旧运行组的切换步骤见[服务器组配置](docs/服务器组配置.md#进程命名与旧运行组切换)。

[server.yaml](code/server/config/server.yaml) 的 `runDirectory` 配置运行记录根目录，必须是相对仓库根目录的路径，默认 `logs/server-runs`。脚本固定工作目录并创建本轮子目录，通过 `TGAME_SERVER_RUN_DIRECTORY` 传给服务器；`TGAME_SERVER_CONFIG` 直接指向源配置。服务器不创建运行目录。固定管理指针及互斥锁保存在 `logs/tools/server-scripts/`，指针记录本轮相对运行目录；补起和停止先定位原组；补起读取源配置，停止不依赖配置。修改源 runDirectory 在创建新组时生效。

每轮可执行文件副本保存在 `build/server-runs/`，不复制或保存环境 YAML。服务器在后台运行，真正就绪以 `logs/server/` 中的 `PROCESS_READY` 为准。脚本进程组与控制台进程组分别管理，`StopAll` 和 `KillAll` 仅操作脚本组。正常停止超时返回非零退出码，不自动强退；可用 `-TimeoutSeconds 30` 调整等待时间。自动化建议直接调用 `pwsh -NoProfile -File tools/scripts/powershell/StartAll.ps1`；调用 BAT 时设置 `TGAME_NONINTERACTIVE=1` 可避免失败后等待按键。

不连接外部服务的脚本检查：`pwsh -NoProfile -File tools/scripts/powershell/Test-ServerScripts.ps1`，使用隔离假进程验证起停、退出码和进程识别。

## 服务器控制台

Windows 上双击 `tools\scripts\Start-ServerConsole.bat`，或在项目根目录运行它。进程基础框架使用本机游戏进程及下文的 ZooKeeper 隧道。打开窗口和查看已有日志可以离线进行。使用 `-Check` 可验证控制台能否加载。

- **启动服务器** 按 [进程数量配置](code/server/config/process.yaml) 拉起各类型的全部实例。再次执行会补起缺少的进程，并直接读取源配置。配置格式、实例命名与就绪条件见 [服务器组配置](docs/服务器组配置.md)。双击 **关闭服务器** 后勾选本次要关闭的实例。关闭控制台窗口后服务器继续运行，下次打开可继续管理。
- **导出 Protobuf** 生成协议 C# 源码。**编译服务器 C#** 构建服务端工程。**编译并重启** 在构建成功后切换到新一轮进程，编译失败时可在命令输出中查看原因。
- 右栏为每个启动槽位创建独立页签，认领身份后显示实际进程名。可以滚动或搜索进程名、PID 切换实例；搜索偏好和选中项按稳定槽位保存。绿点表示已收到当前进程的 `PROCESS_READY`，此后依赖断线或日志读取积压不撤销就绪；失败、停止和退出仍更新对应状态。
- 各页签保留最近 1000 行。按 `Ctrl+F` 搜索，`F3` 和 `Shift+F3` 跳到下一条、上一条匹配日志，也可勾选“仅匹配行”来过滤显示。清空显示后继续接收新日志，磁盘上的滚动日志可用于复盘。

### 项目配置与用户配置

| 范围 | 保存位置 | 内容 |
| --- | --- | --- |
| 项目 | [控制台配置](tools/server-console/project.json) | `environmentName` 是左栏显示的环境名称。`commands` 决定可用命令和显示顺序。可选值为 `Start`、`Stop`、`ExportProtobuf`、`Build`、`BuildAndRestart`。 |
| 项目 | [服务端进程数量](code/server/config/process.yaml) | 决定脚本及控制台初始启动数量，并作为服务器首次连接门槛。 |
| 用户 | `%LOCALAPPDATA%\TGame\ServerConsole\<工作目录标识>\user.json` | 关闭窗口时保存尺寸、最大化状态、当前页签，以及各进程的搜索词、仅匹配行和跟踪最新选项。每个 Windows 账户和工作目录分别保存。 |

项目配置随 Git 提交，下次打开控制台时生效。个人设置在本机自动生成。实际进程状态由控制台从运行实例和日志重新读取；独立存储联调所需凭据取自环境变量或本机秘密配置，不写入仓库。

完整自动化验收通过 `pwsh -NoProfile -File tools/scripts/powershell/Test-ServerConsole.ps1` 运行。执行前须说明范围与预计耗时并获得明确同意，再启动测试隧道。脚本在 `build/console-check/` 中建立独立工作目录，验证起服、选关、补起、重新接管以及编译成功和失败时的重启行为。

## 服务器环境

服务端通过 `TGAME_SERVER_CONFIG` 显式选择 YAML 文件；未选择或基础配置不完整时拒绝启动。进程基础框架要求环境名、相对运行目录、进程数量与拓扑以及完整 `zooKeeperOptions` 配置，`loggingMinimumLevel` 可选，默认 `INFO`。启动不要求数据库地址、账号或密码；独立存储工具使用时自行校验所需配置与凭据。

[server.yaml](code/server/config/server.yaml) 是本地默认入口，脚本与控制台优先使用 `TGAME_SERVER_CONFIG` 指定的入口。它通过 `include: [ops, process, scene]` 引用同目录的三个文件；各文件独立解析后合并顶层字段，重名直接失败，YAML 锚点和别名只在单文件内有效。Engine 的 `ServerConfiguration` 一次解析、严格绑定并校验核心配置、数量和拓扑；宿主将该实例及其持有的 `Group`、ZooKeeper/ID 选项注册为 IoC 单例，不另建宿主配置对象，也不自动热重载。启动器直接传递源配置路径，重新接管和补起也读取源配置，不保存独立 YAML 快照。

总入口示例（其引用文件也必须存在）：

```yaml
include: [ops, process, scene]
environment: test
loggingMinimumLevel: DEBUG
runDirectory: logs/server-runs
```

[ops.yaml](code/server/config/ops.yaml) 包含 MongoDB、Redis、ZooKeeper 的连接参数及密码变量名。基础框架不建立存储连接。

主动连接规则由 [process.yaml](code/server/config/process.yaml) 的 `connections` 声明，必须无环。运行时持续发现在线实例；同文件的 `processes` 决定初始启动数量和各类型首次连接门槛，数量不构成连接上限。

## 服务器运行与验证

当前服务器提供 ZooKeeper 占号和发现、进程连接、基础 RPC、日志和 ID。BaseSvr 和 DBMgrSvr 在地址发布并记录 `PROCESS_READY` 后各创建一个进程级 SinglePoint。实体经当前全部 RouterSvr 确认登记后才可调用，进程就绪独立于实体就绪。ProfileSvr 业务按需接入。独立存储工具和共享业务协议继续保留。

实体存档由 BaseSvr 直连固定分片上的 DBMgrSvr。分片名单、排队容量和 Mongo 集合名取自 `ops.yaml` 的 `entityStorage`。DBMgrSvr 在首次存档请求时读取 `mongo.passwordVariables.dbmgr` 指定的环境变量，复用该进程的 Mongo 客户端。

主存档以实体 ID 为键，按数据库版本条件更新，最近一次写入的回执与字段变更一同提交。后续写入先将前一份回执保存在同库的 `<集合名>_receipts` 集合，再推进主存档版本。回复丢失时，使用原请求 ID、预期版本和同一份快照重试，即使已有后续写入也能获得原确认版本。

以下是短时本地检查入口，不启动服务器组，也不连接外部 ZooKeeper 或数据库。按改动选择所需检查：

```powershell
# 基础节点、握手、就绪、请求关联、超时与取消。
dotnet run --project code/tests/engine/TGame.EngineTests.csproj -- --engine

# 控制台 ProcessReady 状态、身份跟踪、恢复与精确停止。
dotnet run --project tools/server-console/tests/ServerConsole.Check.csproj -- --state-only
```

测试无参数时运行 `--engine`，`--node` 只运行节点通信专项。动态连接、日志、配置、ID 和独立存储检查见[服务器启动与动态发现](docs/服务器组配置.md)、[代码 Review 路径](docs/代码Review路径.md)及[统一 ID 生成](docs/雪花ID.md)。外部服务联调或完整控制台验收须先说明范围与预计耗时，获得明确同意后执行。历史测试记录不代表当前版本已完成联调。

宿主启动依次完成日志 → 配置 → 构建 IoC 根容器 → ZooKeeper 会话与空地址临时占号 → ID → 监听及主动依赖连接 → 地址发布 → `PROCESS_READY`。首次启动要求每种主动目标类型达到配置数量，`FirstLinks` 达标后完成一次，`ServerNode.Ready` 由其完成状态派生并保持为真；无主动依赖的 RouterSvr 可直接就绪，不等入站。依赖断线只影响对应连接与 RPC，发现和重连持续运行。连接握手只交换进程身份。

所有进程（含 GateSvr）都在本机回环地址的随机端口提供内部 HTTP/2 `LinkService`。`LISTEN` 记录该内部地址。首次连接门槛满足后，宿主只将这个地址发布到 ZooKeeper。GateSvr 另用一个回环随机端口，以 HTTP/1.1 同源提供客户端首页、WASM 资源及 `/play/main`、`/play/scene` 两条 WebSocket。浏览器入口取自该 Gate 实例 `BROWSER_LISTEN` 记录的 `detail`。

服务端入口 [Program.cs](code/server/app/Program.cs) 只接受 `<进程类型>`，例如 `SceneSvr`；运行目录优先读取 `TGAME_SERVER_RUN_DIRECTORY`，未设置时使用源配置的 `runDirectory`，相对进程工作目录解析。脚本与控制台均把工作目录设为仓库根目录，并预先创建本轮运行目录。类型启动后通过 ZooKeeper 自动抢占从 1 开始的空闲实例编号，统一生成为 `SceneSvr1`、`SceneSvr2` 等名称。空地址节点不参与服务发现，但可证明尚未发布地址的主动连接方持有合法身份。强制终止后，旧节点在会话过期时删除；期间新进程可抢占其他空闲编号。

手动起服从仓库根目录执行；依赖类型应分别启动，例子和默认连接关系见[服务器启动与动态发现](docs/服务器组配置.md)：

```powershell
dotnet build code/server/app/TGame.Server.csproj
$env:TGAME_SERVER_CONFIG = (Resolve-Path code/server/config/server.yaml).Path
pwsh -NoProfile -File tools/scripts/powershell/New-ServerRunDirectory.ps1 -Configuration $env:TGAME_SERVER_CONFIG
dotnet build/bin/TGame.Server/debug/TGame.Server.dll RouterSvr
```

服务进程认领身份前，将日志写入本轮运行目录的 `startup/<PID>-<启动UTC ticks>/`，因此配置加载、ZooKeeper 初始化和占号失败也可在控制台查看。未指定 `TGAME_SERVER_RUN_DIRECTORY` 时，启动日志保存在服务日志根目录的同名子目录。认领身份后写入 `logs/server/<实例名称>/`，例如 `logs/server/LoginSvr1/`。文件名使用本机时间 `yyyyMMddHHmm.log`：自然跨小时切分时分钟固定为 `00`，例如 `202607112300.log`；约满 10 MiB 时按实际分钟分片，例如 `202607112317.log`，同一分钟再次分片使用 `_001.log`、`_002.log`。重启后追加到该小时最新的可用分片。每行是一条 JSON 事件，控制台通过 PID、角色、实例和记录时间筛选当前进程的日志。`TGAME_SERVER_LOG_ROOT` 可指定服务日志根目录。控制台依据 INFO 级别的 `PROCESS_READY` 记录启动完成，最低级别设为 `ERROR` 时无法准确显示就绪。

独立引擎项目 [TGame.Server.Engine.csproj](code/server/engine/TGame.Server.Engine.csproj) 承担进程拓扑、gRPC 接入、连接管理、服务发现、基础 RPC、日志与 ID；可以单独构建，不引用宿主或业务 Shared。宿主 [TGame.Server.csproj](code/server/app/TGame.Server.csproj) 显式引用 Engine 与 Shared，使用 .NET 内置 IoC 容器组装进程服务；ZK、ID 和节点使用共享实例，使用方通过构造函数接收依赖。配置显式加载并注入；日志在配置加载前创建，注册到容器共享，由宿主最后释放以记录启动与清理失败。

基础 RPC 通过 `ServerNode.CallPeerAsync<TReply>` 直接向已连接的进程实例发送请求，支持请求关联、错误、超时、取消和断线。接收端按消息类型调用已绑定的方法，未绑定的方法返回 `Unimplemented`。实体 RPC 经 RouterSvr 查询归属并转发到持有实体的进程。连接服务和信封定义见 [transport.proto](code/server/engine/protocols/transport.proto)，通过 `Any` 承载负载。引擎协议生成到 `code/server/engine/generated/protocols/`，业务 [profile.proto](code/shared/protocols/profile.proto) 生成到 `code/shared/generated/protocols/`；控制台导出命令同时处理两者。

唯一 ID 通过注入的 `IdGenerator` 实例调用 `ids.GenId()` 生成，宿主显式初始化容器中的共享实例，通过同一 ZooKeeper 代理申请雪花 worker 编号；worker 编号与进程实例编号独立。基础框架用于请求和连接 ID，保留的存储工具用于缓存占用标记，详见[统一 ID 生成](docs/雪花ID.md)。各进程需统一重新构建并重启，不能混用旧实体协议与当前基础协议。

### 独立存储工具

[MongoStorageSettings](code/server/engine/configuration/MongoStorageSettings.cs) 是 Engine 中的纯配置类型；[MongoStorage](code/server/logic/storage/MongoStorage.cs) 在 logic 中负责客户端创建与连接检查。`MongoStorageSettings.Load` 要求完整有效的服务器配置，不接受只有 Mongo 节的片段；[ops.yaml](code/server/config/ops.yaml) 提供独立 MongoDB 配置示例。调用方显式提供密码，配置文件不保存密码。DBMgrSvr 进程启动不调用这些工具，也不以数据库检查决定就绪。

[ProfileStore](code/server/logic/storage/ProfileStore.cs) 与 [StorageConnections](code/server/logic/storage/StorageConnections.cs) 保留 MongoDB/Redis 存储能力，使用时要求完整的存储字段与配置指定的凭据变量。本地示例变量为 `TGAME_MONGO_PASSWORD` 和 `TGAME_REDIS_PASSWORD`。Profile 存储工具供独立调用。生产玩家流程由 DBMgrSvr 按需连接 MongoDB，账号、角色目录和 Player 存档使用 `mongo.passwordVariables.dbmgr` 指定的凭据。

## 云服务器连接

统一读取本机 `$env:USERPROFILE\.ssh\config`（当前为 `C:\Users\Administrator\.ssh\config`），通过 `TGame-server` 别名连接。在项目根目录执行：

```powershell
.\tools\scripts\Connect-Server.bat -Check                         # 验证连接
.\tools\scripts\Connect-Server.bat                                # 交互登录
pwsh -NoProfile -File .\tools\scripts\powershell\Connect-Server.ps1 -RemoteCommand 'hostname && uptime'
```

连接参数、文件传输、SSH 隧道及排查方式见 [云服务器标准连接方式](docs/服务器连接.md)。

本机工具与云端基础服务已配置，访问入口、凭据位置和验收结果见 [环境配置落地记录](docs/环境配置落地记录.md)。项目统一使用 **BAT 入口 + PowerShell 7 实现**；可双击 BAT，也可从 CMD、Windows PowerShell 5.1 或 PowerShell 7 调用。运行 `./tools/scripts/Start-EnvironmentTunnel.bat` 启动环境隧道；双击启动可使用 `tools/scripts/Start-EnvironmentTunnel.bat`，窗口会保留结果。云端配置与备份维护见 [部署说明](deploy/README.md)。

**项目标准：本机访问云端数据库、中间件、管理页面及知识服务，统一走 SSH 隧道。** 这些服务的云端发布端口和本机转发端口均绑定 `127.0.0.1`，不采用公网 IP 白名单直连。云端容器之间使用内部服务地址；玩家公共入口另行规划。协作约定见 [AGENTS.md](AGENTS.md)。

## 当前技术选型

| 模块 | 技术方案 | 版本 | 说明 |
| --- | --- | --- | --- |
| 服务器 | C# 标准 .NET 服务器 | .NET 10 LTS / C# 14 | 引擎层与业务层语言统一，均使用 C# 14 |
| 桌面客户端 | Godot 4.7.2 .NET | .NET 10 / C# 14 | 日常游戏入口，分为引擎、业务和 Godot 表现层 |
| 调试客户端 | Blazor WebAssembly | .NET 10 / C# 14 | 在浏览器中验证服务器功能 |
| 存盘数据库 | MongoDB | 9.0.4 | 用于持久化存储 |
| 缓存数据库 | Redis | 8.10.3 | 用于缓存 |

## 服务端设计约定

当前进程角色、连接拓扑、基础通信与扩缩容连接数见 [服务器架构与进程拓扑](code/agents/服务器架构与进程拓扑.md)。以下热重载约定属于后续业务设计，当前尚未实现对应加载边界。

- 引擎层与业务层分离，引擎层常驻，不参与业务热更新。
- 核心要求是支持不重启进程的业务热重载。计划采用可回收的 `AssemblyLoadContext` 加载业务 DLL，通过 `LogicRouter` 切换业务实现。
- 通过常驻转发方法封装 `LogicRouter`，减少热更新机制对日常业务开发的影响。
- 热更新范围限定为业务函数逻辑，数据结构、RPC 协议及共享接口保持稳定。
- 服务端采用常规 CoreCLR / JIT 运行方式，不采用 Native AOT 发布。

客户端与服务器可以共享协议消息、枚举、数据定义及适合跨端使用的通用 C# 代码。游戏的权威状态和业务判定由服务器维护，客户端通过网络协议提交操作并展示结果。

## 配置数据的组织与格式约定

服务器运行 YAML 已使用统一加载和校验机制；其余配置类别的加载与热重载机制按各自后续设计确定。

| 配置类别 | 维护方式 | 产物格式 |
| --- | --- | --- |
| 策划表格配置 | 策划维护 Excel，由工具导出 | 自动生成的 C# 源码 |
| 服务器运行配置 | 按开发、测试、生产环境维护 | YAML 文件 |
| 编辑器生成的玩法配置 | 在行为树、技能等编辑器中维护 | 采用具体编辑器的原生导出格式，不强制使用 JSON |
| 运营动态配置 | 开发者在一个 C# 文件中集中维护开关及参数 | 手写的 C# 配置源码 |

两类 C# 配置编译进程序集；YAML 作为独立数据文件加载，编辑器产物由配套运行时或加载组件处理。需要运行中调整的 C# 配置值不声明为 `const`。

## 第二阶段实体系统规划

本节记录 E01–E25 当时的拆分提案与讨论结论。第一版覆盖进程逻辑线程、实体生命周期与通信、ProcessSinglePoint、属性封装及存盘。Scene 双实体关系、实体迁移、AOI 和客户端属性同步见后续规划。

### 提交、review 与合并方式

- 默认一次只推进一个提案。启动该项时细化接口、涉及文件与验证范围，不一次生成全部实现代码。
- 每个提案形成独立、可编译、可小范围验证的改动，并单独提交；提交说明标明下表编号。必要的协议、配置、生成规则和检查随所属功能一起交付，不留到最后补齐。
- 本轮按 E01 至 E25 顺次开发。每项通过小范围检查后单独提交并推送到对应的 `entity-thread-E编号` 分支。下一项从上一项已推送的提交继续，相邻分支的差异即为单项 review 范围。
- 各提案推送后交用户集中 review。反馈处理完毕并获得用户确认后，再安排合并。
- 一项仍然过大时继续拆分；每次 review 聚焦一种行为，不能要求审查者同时理解调度器、生成器和数据库协议。相互关联的功能可以先用测试入口验证，尚未完成的能力不提前接入生产启动流程。
- 每项只做必要的短时检查。完整集群、真实数据库联调或耗时测试仍需提前说明范围和预计耗时并取得同意；不把全量验收设成每次小改动的默认动作。

### 已确定的设计边界

**执行与生命周期**

- 整个进程共享一条实体逻辑线程，实体业务和属性修改串行执行；网络、数据库等 I/O 异步完成后，将实体逻辑续体投递回该线程。实体等待 RPC 时允许处理新消息，`await` 不阻塞逻辑线程。
- `EntityManager` 是 App 根容器持有的进程级单例，独立于 `ServerNode`；维护创建请求列表和活跃实体列表，不使用静态服务入口。
- 创建默认异步。新实体完成初始化和当前所有 RouterSvr 的注册后，才加入活跃列表并完成创建；活跃列表中的实体才可被调用。创建期间调用返回 `Unavailable`，通知不缓存。没有 RouterSvr 时创建失败；成员离开后允许向剩余当前成员完成注册，临时断线不能当作成员离开。
- 开始销毁即从活跃列表移除，拒绝新调用并请求取消已有处理；撤销路由，收尾已有处理及销毁回调。需要持久化的实体在最终快照生成后停止属性修改，完成最后一次保存才释放剩余资源；保存失败不报告销毁成功，保留重试所需数据。最终保存不能使用已取消的业务请求令牌。销毁实体不等于删除存档。

**身份、通信与 SinglePoint**

- 实体首次创建时生成 ID，生命周期内不变；恢复存档时恢复原持久身份。RouterSvr 全量登记实体归属，普通实体 RPC 经 RouterSvr 转发，初版不设计 RouterSvr 之间的互联转发。
- 先编写 `.proto`，再实现实体上的 C# 远程方法；支持类似 `Task<Reply> MethodAsync(Arg1 arg1, Arg2 arg2)` 的业务写法，由适配代码打包协议参数。调用方按实体 ID 调用，不要求持有实体对象引用。请求与单向通知明确区分，不采用 C# 方法标注反向生成 proto。
- 继承链为 `EntityBase → SinglePointBase → ProcessSinglePointBase → BaseSvrSinglePoint` 等具体业务类。同一进程至多一个进程级 SinglePoint，首批启用角色与时机在 E09 明确；场景实例级 SinglePoint 留到后续。进程广播按类型发送单向通知，不等待各目标业务执行结果。
- 实体注册是引擎基础能力，不能依赖尚未完成注册的 SinglePoint 才能调用；进程基础就绪与实体是否可调用分别管理，避免起服循环依赖。

**属性与分层**

- 属性与标签以 proto 为定义来源。业务以普通属性赋值、嵌套访问和集合操作修改数据，封装负责在修改时自动标脏；不要求手动调用 `MarkDirty`，不采用保存时全量比较快照来发现修改。
- Persistent 属性参与存盘；NonPersistent 属性不存盘，但未来迁移需要携带。普通临时 KV 不参与存盘或迁移；声明为实体属性的 map 不属于临时 KV。
- 持久化标签沿嵌套属性继承。父属性不存盘时，整棵子树不存盘，子字段不能重新开启；父属性存盘时可以排除子字段。可见性与持久化独立，`AllClients` 指自己及相关观察者，不是全服广播；初版保留可见性元数据，不实现分发。
- Engine 承担通用元数据、属性节点、受控集合、标脏、快照和调度；具体业务实体及属性封装归服务器业务侧，业务协议归 Shared，数据库驱动与存储实现归 logic，App 组装依赖。Engine 不引用业务 Shared，不为解析 option 强制增加程序集。
- 属性封装和协议消息由同一份定义生成，运行时属性只保留一份权威值；协议消息作为传输或保存快照，不维护另一份长期同步的数据副本。生成代码不手工修改。

**存盘**

- 初版先完成 Base 侧持久实体的存盘，不引入 Scene 数据汇总。支持定时存盘、主动立即发起存盘的异步接口，以及销毁时最终存盘；主动调用仍遵守同一实体的保存顺序。Profile 摘要与缓存不充当实体主存档，不随本阶段自动恢复 Profile 业务入口。
- 全量保存全部 Persistent 属性，差量只保存变化的持久数据；两种模式都递归过滤 NonPersistent 子字段。首次建立存档需要全量，清空、删除、置零必须能明确表达。
- 根据固定的持久实体 ID 做 hash 选择一个 DBMgrSvr。同一实体在该 DBMgrSvr 上排队，前一次数据库操作完成后才开始下一次；不同实体可以并行。不能以广播方式保存，也不能只按顺序发起多个并发数据库操作。
- 存盘使用逻辑线程上生成的独立快照。写入成功后只能确认本次快照对应的脏版本，等待期间的新修改仍保留；失败不能清除未保存状态。超时重试还需要识别已经执行但回复丢失的保存，不能仅凭本地队列推断数据库结果。
- 正常停机时 BaseSvr 等待最终存盘确认，再释放连接。若 DBMgrSvr 暂时不可用，BaseSvr 保留冻结的实体，按 `entityStorage.finalRetryMilliseconds` 重试。整组正常停机先等待 BaseSvr 退出，再停止 DBMgrSvr 和 RouterSvr。

### 小提案清单

编号对应提案、提交说明和远端审查分支。依赖列给出直接前置项。每项保留自己的短时行为检查，最后再验收组合行为。

#### A. 线程、实体与通信

| 编号 | 提案范围 | 前置 | 主要 review / 验收点 |
| --- | --- | --- | --- |
| E01 | 进程逻辑线程与有界投递队列：启动、投递、停止及积压处理 | — | 业务只在指定线程执行；队列满时行为明确；停止不遗留未完成任务，不引入实体路由 |
| E02 | 异步续体调度：实体任务的 `await` 恢复、异常与取消 | E01 | RPC 等待不阻塞线程；续体回到逻辑线程；同一实体等待期间可处理新消息，没有业务并发执行 |
| E03 | `EntityBase` 与 `EntityManager`：身份、创建请求、活跃实体及 IoC 组装 | E02 | 请求列表与活跃列表分离；尚未激活的对象不可被查找调用；不提供跳过 Router 注册的生产创建路径 |
| E04 | RouterSvr 的实体归属登记与撤销协议、处理入口 | E03 | 单个 Router 保存完整归属；重复登记、归属冲突、失效进程和旧撤销请求有明确结果；入口不依赖已注册 SinglePoint |
| E05 | 异步创建与全 Router 注册屏障、成员变化及登记补齐 | E04 | 全部当前成员确认后才激活；零 Router、部分失败和取消正确回滚；区分断线与离开，新 Router 获得应有登记 |
| E06 | proto 远程方法定义与 C# 参数适配、本地派发 | E05 | 多参数正确打包/解包，按实体 ID 找方法；请求/通知语义明确；不可用对象不执行方法；业务分派不侵入通用传输层 |
| E07 | RouterSvr 转发实体 RPC：请求、响应、错误、超时和取消 | E06 | 跨进程调用闭环；初始化或销毁中的目标返回 `Unavailable`；等待期间仍处理其他消息；不增加 Router 互联 |
| E08 | 基础销毁流程：移出活跃列表、撤销登记、取消与收尾 | E07 | 拒绝新调用，排队消息不落到已销毁对象；自身处理发起销毁不等待自身而死锁；此时不接入持久实体 |
| E09 | SinglePoint 基类链及进程级 SinglePoint 生命周期 | E08 | 通用基类归 Engine，具体角色类归业务；每进程一个；起服、注册与就绪无循环依赖；不实现场景级 SinglePoint |
| E10 | 按进程类型广播通知，由目标进程 SinglePoint 承接 | E09 | 一个 Router 执行扇出，避免向所有 Router 重复发送；无普通实体的进程也能接收；不收集业务返回值 |

#### B. 属性定义、封装与快照

| 编号 | 提案范围 | 前置 | 主要 review / 验收点 |
| --- | --- | --- | --- |
| E11 | proto 属性 option、元数据注册与嵌套标签解析 | E03 | 区分未声明与明确关闭；父级禁止存盘不能被子级开启；同一 message 在不同字段位置的有效标签不混用；无 Engine → Shared 依赖 |
| E12 | 普通属性封装生成与实体访问器、修改时标脏 | E11 | 业务可直接赋值；字段定义不手工维护两份；属性修改限定逻辑线程；普通赋值与值清空均能记录 |
| E13 | 嵌套属性对象的生成、归属绑定与变化传递 | E12 | 深层修改传到正确顶层属性；替换/移除后旧引用不再污染原实体；按完整路径应用存盘标签，防止绕过封装 |
| E14 | 受控列表及元素变化跟踪 | E13 | 增删、替换、清空和元素内部修改都能标脏；移除元素解除关联；不暴露可绕过跟踪的原始可变列表 |
| E15 | 受控 map 及值对象变化跟踪 | E13 | 新增键、改值、删除、清空和嵌套值修改都能标脏；键与值的存盘语义明确；不暴露原始可变字典 |
| E16 | 完整持久属性快照与数据恢复适配 | E14、E15 | 递归排除非存盘字段；快照不随后续修改变化；恢复不误标脏；区分不存在、默认值和空集合；不用 MongoDB 验证 |
| E17 | 差量快照与保存确认后的脏版本处理 | E16 | 按顶层属性生成过滤后的差量；保存期间再次修改不能被旧确认清除；失败保留脏状态；清空/删除可表达 |

#### C. DBMgrSvr 与存盘生命周期

| 编号 | 提案范围 | 前置 | 主要 review / 验收点 |
| --- | --- | --- | --- |
| E18 | DBMgrSvr 的 hash 选择、存储请求入口与按实体排队 | E02、E09 | 各 BaseSvr 对同一 ID 选择一致；同实体数据库操作完成后再出队，其他实体可并行；有界积压；用假存储验证，不混入 Mongo 实现 |
| E19 | MongoDB 存档适配：全量写入、读取与记录版本 | E16、E18 | 固定身份与实体类型正确关联；读取缺失、类型不符和写入失败明确返回；数据库实现留在 logic，服务启动范围明确 |
| E20 | MongoDB 差量更新与保存重试保护 | E17、E19 | 差量不覆盖未修改字段，删除/清空正确；旧版本不能覆盖新状态；重复请求及已写入但回复丢失的重试可识别 |
| E21 | 实体主动 `SaveAsync`，接通快照、DBMgr 请求与结果确认 | E05、E20 | 全量/差量选择明确，首次保存完整；Task 在数据库确认后完成；同实体多次调用有序；错误不会清除脏状态 |
| E22 | 定时存盘调度与配置 | E21 | 周期、批量和并发限制来自 YAML；错峰执行；无变化时跳过；失败保留后续重试机会，不形成无限积压 |
| E23 | 异步读档并创建持久实体 | E05、E19 | 恢复固定 ID 和持久属性，再完成全 Router 注册并进入活跃列表；读档失败不发布实体；恢复不执行新建奖励等业务初始化 |
| E24 | 持久实体销毁时的最终保存 | E08、E21 | 先不可调用、再收尾并冻结属性；前序保存与最终保存有序；独立清理令牌；失败保留快照且不报告成功，成功后无持久属性修改 |
| E25 | 最小 Base 业务实体接入及组合行为验收 | E10、E22、E23、E24 | 使用普通属性、嵌套对象、列表/map 和一个远程方法贯通创建、调用、存盘、读档、销毁；核对最终数据，不实现 Scene 或真实玩法 |

前三组分别形成“实体可通信”“属性可跟踪”“持久实体可完整运行”的里程碑。E25 只验证组合行为，不承接前面遗漏的错误处理或大规模补测试。涉及真实外部服务的验证单独说明并取得同意。

E25 接入的 `BaseCounterEntity` 由 GateSvr 向已连接的 BaseSvr 发送 `OpenBaseCounter` 后创建，传 `load_id` 则恢复已有实体。拿到 ID 后，业务可经 RouterSvr 调用 `AdjustAsync(id, key, amount)`。每次调用更新总分、分项计数和最近一次的键，首次出现的键按顺序记入列表。BaseSvr 可主动调用 `SaveAsync`，销毁时也会确认最后的修改。

在仓库根目录运行 `dotnet run --project code/tests/engine/TGame.EngineTests.csproj -- --base-entity-flow` 可以检查整条流程。该检查使用内存连接传递实际协议帧，并在内存中执行 MongoDB 适配器生成的 BSON 命令。

### 对应提案需要落实的细节

以下为拆分时的默认建议或尚需定案的实现边界，不作为已经全部确认的接口：

- **E09–E10**：初版优先接入 BaseSvrSinglePoint 和存储服务需要的 DBMgrSvrSinglePoint。GateSvr 未直连 RouterSvr，RouterSvr 自身也没有跨 Router 连接，不能直接套用其他角色的实体注册流程；相应入口路径在角色接入提案中明确，不为 SinglePoint 隐式扩展连接拓扑。
- **E11–E15**：未标注的顶层属性建议默认 NonPersistent / ServerOnly，嵌套字段默认继承；客户端可见范围建议只允许子级收窄。确定 option 的表达、冲突处理、子对象重复挂载规则和生成代码位置。Base/Scene 归属标签的实际分配随后续 Scene 提案接入。
- **E17**：初版建议按顶层属性保存差量，嵌套变化后替换该属性经过筛选的完整持久数据；集合内部元素级、任意深度路径级差量后续再扩展。
- **E18**：确定稳定 hash 算法与一致的 DBMgrSvr 成员集合。建议初版固定分配集合，目标不可用返回 `Unavailable`，不依据各进程瞬时在线列表重新 hash；动态成员切换需先定义旧队列交接。`process.yaml` 的启动数量/首次连接门槛不能直接冒充存储分片成员配置。
- **E19–E20**：确定文档结构、字段标识、数据结构版本、存档版本以及保存请求标识；区分脏版本与数据库并发版本，明确超时后结果未知时的重试流程。存储请求建议复用 BaseSvr ↔ DBMgrSvr 直连作为进程级服务调用，不改变普通实体 RPC 经 RouterSvr 的规则。
- **E21–E24**：定时和最终保存建议默认差量，首次保存全量；普通新建是否强制立即写库由业务入口明确。落实保存超时、队列容量、周期、最终保存失败后的重试与退出行为。正常销毁的最终存盘是已确定要求，不能退化为发出通知就释放对象。

### E25 当时的后续规划

下表保留当时的设想。此后已落地场景实例 SinglePoint、玩家双实体和 AOI 可见状态同步。当前 `PlayerSoul` 使用 Player 存档里的固定 `SoulId`，角色在主场景与副本间往返时保留该 ID。

| 事项 | 保留的约束 | 后续需要解决 |
| --- | --- | --- |
| Base / Scene 双实体 | 需要存盘的 Scene 实体必须对应可存盘的 Base 实体；两者 ID 不同。BaseEntityId 固定，SceneEntityId 每次新建生成；存档键、DBMgr hash 和保存队列统一使用 BaseEntityId | 关联关系、Base/Scene 属性归属标签、Scene 快照汇总到 Base、旧 Scene 迟到数据校验 |
| 场景实例 SinglePoint | 每个场景实例有对应 SinglePoint，进程级 SinglePoint 仍只有一个；场景级基类继承 SinglePointBase | 类型与作用域寻址、场景创建/销毁顺序 |
| 实体迁移 | 场景容器本身不迁移；B 进程先创建空场景承接对象，再迁移场景 SinglePoint，随后逐步迁移其他实体。迁移的实体保留 ID，已声明的 Persistent / NonPersistent 属性都携带，临时 KV 不携带 | 路由切换、数据交接、在途调用与存盘顺序；创建承接对象不等于给被迁移实体生成新身份 |
| AOI 与客户端同步 | OwnClient / AllClients 等可见性标签保留语义，存盘规则独立 | 观察关系、属性分发与客户端差量协议 |
| Router 互联及 DBMgr 动态扩缩容 | 本轮不设计 Router 间转发，也不自动切换存储归属 | 拓扑与转发规则、分配版本、旧请求收尾及防止跨实例乱序写入 |

后续每项启用新运行能力时，同步更新当前架构说明和适用的协作规范；不因本规划提前宣称功能可用，也不自动修改 `docs/代码详解/`。
