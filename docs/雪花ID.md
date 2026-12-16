# 统一 ID 生成

引擎通过 `IdGenerator.GenId()` 返回十进制正整数字符串。连接、RPC 请求和实体创建共用同一个进程级生成器。协议继续使用字符串，[IdText](../code/server/engine/identifiers/IdText.cs) 接受无前导零的正整数，范围覆盖原有 ID 和新的 `UInt128`。

## 位布局

[SnowflakeSequence](../code/server/engine/identifiers/SnowflakeSequence.cs) 先把 Unix 毫秒时间戳转成 `UInt128` 再移位。最低位编号为 0。

| 位 | 长度 | 内容 |
| --- | ---: | --- |
| 127–112 | 16 | 预留，当前为零 |
| 111–48 | 64 | UTC Unix 毫秒时间戳 |
| 47–38 | 10 | `ProcessType` 的固定数值，已用编号不可重排 |
| 37–16 | 22 | `ChannelId`，从 1 到 4,194,303 |
| 15–0 | 16 | 同一进程在该毫秒内的序号，从 0 到 65,535 |

[ServerProcess.ProcessId](../code/server/engine/configuration/ServerGroup.cs) 将类型和实例编号合成 32 位。相同时间戳下，不同类型的 1 号实例会产生不同的 ID。序号耗尽时，生成器在锁外等待下一毫秒。时钟回拨时拒绝发号，直到本地时间追平。

## 进程身份与发号

[IdGenerator](../code/server/engine/identifiers/IdGenerator.cs) 从构造函数取得进程身份，构造完成后即可调用 `GenId()`。发号只使用本地时钟、进程身份和序号，不检查 ZooKeeper 会话。

[宿主](../code/server/app/Program.cs) 在监听启动后创建带地址的临时节点，确认实例身份独占后再建立依赖连接。重名时启动失败。会话失效时宿主发起停服，已在执行的工作仍可发号，直到容器释放生成器。

共用 ID 空间的进程必须共用同一 ZooKeeper 占号范围。跨机器复用同一进程身份时，新实例首次发号的时间戳应晚于旧实例最后一次发号的时间戳。生成器只保存本次运行的时间戳。旧版本的 `long` 校验无法读取新 ID，上线前应先升级接收方。

## 小范围检查

在仓库根目录运行以下命令可分别验证位布局与并发、会话失效和容器生命周期。

```powershell
dotnet run --project code/tests/engine/TGame.EngineTests.csproj --no-restore -- --id
dotnet run --project code/tests/engine/TGame.EngineTests.csproj --no-build -- --zookeeper-session
dotnet run --project code/tests/engine/TGame.EngineTests.csproj --no-build -- --ioc
```

如需连接真实 ZooKeeper，可通过 `TGAME_SERVER_CONFIG` 指定配置，运行 `--registry`。该检查使用隔离目录，覆盖重复占号、成员变更和会话关闭后的登记状态。
