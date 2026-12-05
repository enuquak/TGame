# 主场景与副本往返的分项提案

**目标**　一名玩家从主场景进入一个小副本，再回到原主场景。两次切场沿用同一个玩家 Soul，任一时刻只有当前承载方可以执行它的场景逻辑。每个场景整体由一个 `SceneSvr` 实例维护。

**角色与场景**　Base 在 `BaseSvr` 持有玩家身份和存档，Soul 在 `SceneSvr` 持有场景内状态。Base 持有 `SoulId`，Soul 持有 `BaseId`，两个实体分别寻址。场景实例 ID 标识具体的一场运行，进场版本区分同一玩家先后进入同一个场景的两次经历。

**现有基础**　以 [E25 的 Base 实体与后续规划](../../../README.md#第二阶段实体系统规划) 为代码基线。复用每个进程的 `LogicThread`、全 Router 登记、实体 RPC、Base 存档以及内存连接检查。场景运行机制归 Engine，玩家与副本规则归 logic，业务消息归 Shared，App 负责组装。配置由现有 `ServerConfiguration` 读取。

**代码落点**　S01、S02、S05 复用 `code/server/engine/entities/`。玩家类型和场景业务入口放在 `code/server/logic/`，业务协议放在 `code/shared/protocols/`。S03 的配置从 `code/server/config/` 加载，按角色在 `code/server/app/` 组装。X03 涉及现有 `RouterOwnership` 和注册维护。短测随各项放入 `code/tests/engine/`。

**待定的部署选择**　S01–S08 是两种部署共用的前置项。两个场景都在同一进程时使用 L01，分别位于两个进程时使用 X01–X04。两条路径在 S09 汇合，S09–S11 使用相同的玩家入口和往返验收。选择只改变 Soul 的交接方式，每个场景始终完整地运行在一处。

**提交与检查**　这份清单供设计 review，每个编号对应一个提案提交。进入实现后，`scene-soul-<编号>` 每个分支只增加本项的一条代码提交，一并交付协议、实现和本项短测。推送后再继续下一项，集中 review 后合并。文中的检查名称均为拟议入口，沿用 `dotnet run --project code/tests/engine/TGame.EngineTests.csproj -- <入口>`。跨进程行为可先用不同节点的内存连接验证。

## S01 场景实例的创建与查询

**前置**　E25。

在 Engine 的场景容器中新增创建和按实例 ID 查询的入口。每次创建得到独立实例。由所属进程的 `LogicThread` 维护实例状态。主场景和副本是业务用途，实例的身份与承载进程名分开。

**定向验收**　在一个逻辑线程上创建两个实例，按各自 ID 查回同一对象。停止其中一个空实例后，另一个仍可查询。 检查入口为 `--scene-instances`。

## S02 每个场景实例的 SinglePoint

**前置**　S01。

为每个场景实例建立一个可寻址的入口，继承 `SinglePointBase`。通过 `EntityManager.CreateAsync` 登记到当前所有 Router，成功后公布入口 ID。场景关闭时先关入口，再撤销登记。进程级入口继续由 `ProcessSinglePoints` 管理。

**定向验收**　两个实例分别接到发给自己的实体 RPC。延迟一个 Router 的登记确认，入口在等待期间不可用。关闭一个实例后，另一个入口仍可调用。 检查入口为 `--scene-instances`。

## S03 主场景与副本入口的配置和发现

**前置**　S02。

在 YAML 中声明主场景和副本的逻辑名称及承载实例。Base 按逻辑名称取得当前场景实例 ID 和入口 ID，实际调用仍经 Router。建议复用现有 ZooKeeper 会话发布临时入口，入口在 S02 确认后发布，并与承载进程代际关联。两个名称允许指向同一进程。

**定向验收**　分别用同一宿主和两个宿主的配置查询两个入口。主场景先启动或 Base 先启动都能最终查到。失效入口返回不可用，且旧进程的撤销不会删除新入口。 检查入口为 `--scene-instances`。

## S04 玩家 Base 的固定 SoulId

**前置**　E25。

为玩家 Base 的持久属性增加 `SoulId`，与 `BaseId` 分别生成、分别寻址。往返场景始终复用此 ID。建议将该 ID 保存在角色存档中。首次创建时通过现有 `IdGenerator` 分配，Base 的首次保存得到确认后再用该 ID 创建 Soul。沿用 E21/E23 的保存和恢复。

**定向验收**　在同一 Base 上多次查询得到同一 `SoulId`，新建的另一个角色有自己的 `SoulId`。按持久化建议，将 Base 保存、释放并重新载入，取回的两个 ID 分别等于原值。首次保存等待确认期间，外部拿不到可用于创建 Soul 的成功响应。 检查入口为 `--player-soul`。

## S05 按预分配 ID 激活运行时实体

**前置**　E25。

给 `EntityManager` 增加在宿主内部按既有 ID 创建运行时实体的入口。复用 `BeginWithId` 和 `CreateRegisteredAsync` 的冲突检查、登记屏障与失败清理，使 Soul 能使用 Base 已分配的 ID，无须读取一份独立的 Soul 存档。

**定向验收**　预分配 ID 的实体只在全部当前 Router 确认后可见。同时用相同 ID 创建两次最多激活一份，登记失败会清理占位，随后可重试。 检查入口为 `--player-soul`。

## S06 玩家 Base 与 Soul 的双向绑定

**前置**　S04、S05。

玩家实体用对方的 ID 建立关系。Base 返回已分配的 `SoulId`。Soul 激活时接收并保留 `BaseId`。已有配对的重复请求返回同一关系，冲突配对在修改前拒绝。通过实体 RPC 按 ID 回查，释放运行时 Soul 后 Base 仍持有持久身份。

**定向验收**　从 Base 查到 Soul，再从 Soul 查回原 Base。重复同一绑定不会增加实体。尝试将同一 Soul 绑定到另一 Base 时，原关联仍可双向查询。 检查入口为 `--player-soul`。
