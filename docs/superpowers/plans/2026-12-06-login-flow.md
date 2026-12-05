# 登录链路设计（评审稿）

## 登录与首次入场顺序

1. 客户端经 `GateSvr` 发起登录，Gate 将主连接路由到 `LoginSvr`。
2. `LoginSvr` 为本次登录创建 `Account` 实体，再由 `Account` 验证账号。验证成功后才进入角色创建阶段。
3. `LoginSvr` 请求 `BaseSvr` 创建本次登录对应的角色实体 `Player`。Base 确认该实体可调用，并可接管主连接后，向 Login 返回结果。
4. `Account` 开始卸载。Gate 随后将同一条主连接的目标从 Login 切换到承载该 `Player` 的 Base。以 Gate 确认切换为移交完成点，此后由 Base 处理主连接请求。移交所需信息须在卸载前取得，后续确认与重试独立于 `Account` 的生命周期。
5. `BaseSvr` 选定承载主场景实例的 `SceneSvr`，经 Router 请求该场景创建角色的 `PlayerSoul`。`Player` 持有角色固定的 `SoulId`，`PlayerSoul` 使用该 ID，并持有指回 `Player` 的 `BaseId`。Scene 确认实体可调用、双向关系成立且首次进入主场景成功后，Base 才经主连接向客户端返回场景就绪信息，指明目标 Scene 和场景实例。
6. 客户端收到就绪信息后，主动经 Gate 建立到**该 Scene 实例**的另一条场景连接。建立成功后，客户端同时维持经 Gate 到 Base 的主连接和经 Gate 到 Scene 的场景连接。

## 失败与重试边界

| 失败位置 | 恢复行为 |
| --- | --- |
| Account 创建或账号验证失败 | 结束本次登录，清理已创建的 Account。客户端重新登录时重新验证，失败请求不会触发 Player 创建。 |
| Player 创建失败或响应丢失 | 主连接仍归 Login。结果不明时先向原 Base 核实本次创建结果，已有 Player 则复用，确认尚未创建才重试。 |
| Account 已开始卸载，主连接移交未确认 | 以 Gate 记录的主连接目标为准。仍指向 Login 时暂停业务请求并重试同一次移交，已指向目标 Base 时补发确认，避免两端同时处理请求。 |
| PlayerSoul 创建、绑定或首次入场失败 | 保留 Base 主连接，暂缓发送就绪信息。以同一目标场景和固定 SoulId 核对结果，已入场则复用，部分完成则清理本次临时占用后重试。绑定冲突时拒绝覆盖原关系。 |
| 就绪通知丢失、场景连接失败或断开 | 客户端可经 Base 主连接重新取得当前就绪信息，再经 Gate 重试场景连接。仅重连场景无需重新登录、创建实体或重复入场。 |

## 拓扑现状与待定项

当前进程配置声明了 `GateSvr → LoginSvr` 和 `GateSvr → BaseSvr`，尚无 `GateSvr → SceneSvr`。若场景连接依赖 Gate 主动直连 Scene，实施时需补充该拓扑并核对启动依赖。[process.yaml](../../../code/server/config/process.yaml)

主连接与场景连接在逻辑上并存。两者使用独立物理连接还是复用传输通道，留待评审。账号验证的凭据与校验方式、场景连接如何验证客户端并绑定已登录角色及目标场景，也留待评审。
