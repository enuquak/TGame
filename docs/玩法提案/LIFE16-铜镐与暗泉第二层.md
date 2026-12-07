# LIFE16　铜镐与暗泉第二层

在河湾菜圃用 **2 枚铜锭**锻造一把随身铜镐。锻造费和工具一起写入角色存档，重登仍可使用。铜锭沿用一层铜矿和菜圃熔炉的产物，每次投入 2 块铜矿石，换日收 1 枚铜锭。

进入自己的 `FirstDungeon`，走到塌方岩障旁，用铜镐敲开石阶并下井。二层入口有一架回程木梯，向东走能采到一层没有的泉晶。爬梯回到岩障所在格，可以继续原波次、采铜或返回河湾。两层共用一次挑战，楼层决定能看到的人物、矿物和可交互目标。

岩障的开通状态跟随本次私人挑战。在保留期内重进同一挑战，从一层可以直接沿已开的石阶下井；主动退出、实例过期或停服后再建的挑战需要重新开路。每个角色使用自己的实例，开路和采矿均不消耗铜镐。

## 双人浏览器验收

| 操作 | 坐标与选择器 | 应看到的结果 |
| --- | --- | --- |
| A 备料锻造 | 一层铜矿 `(-2,1)` 采四块。回河湾菜圃 `(-5,-2)`，分两炉生火、换日、取锭。点 `[data-farm-action="forge-pickaxe"]` | 少于两锭时按钮禁用；锻造后 `[data-pickaxe-owned="true"]`，背包里有 `[data-tool="copper-pickaxe"]`，重登仍在 |
| A 下井，B 核对私有进度 | 各进自己的暗泉，一层近 `(-5,1)` 选择 `[data-spawn-key="mine-rockfall"] button`，点 `[data-mine-action="rockfall"]` | A 到 `[data-mine-floor="2"]` 的 `(0,0)`；未锻造的 B 仍在一层，自己的岩障仍封闭 |
| A 采泉晶 | 走到二层 `(3,0)`，选中位于 `(4,-1)` 的 `[data-spawn-key="spring-crystal"] button`，点 `[data-mine-action="ore"]` | 背包 `[data-item-id="spring_crystal"] dd` 增加一件；一层铜矿、波次怪和世界出口在二层不可见 |
| A 回程和再入 | 回到二层 `(0,0)` 附近，选 `[data-spawn-key="mine-ladder"] button`，点 `[data-mine-action="mine-ladder"]` | 回到 `[data-mine-floor="1"]` 的 `(-5,1)`，原挑战仍可继续。再选岩障，用 `[data-mine-action="mine-descent"]` 下井 |

材料和数量在 `farm.yaml` 的 `farm.pickaxe`，两端通道、矿脉坐标和资源补充在 `scene.yaml` 的 `FirstDungeon.spawns`。独立短测命令为 `dotnet run --project code/tests/engine/TGame.EngineTests.csproj -- --mine-depths`。
