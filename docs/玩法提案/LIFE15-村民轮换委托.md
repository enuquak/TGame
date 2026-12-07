# LIFE15 村民轮换委托

在河湾主世界走近并选中守桥人 **(−2, 0)**。委托板列出今日、截止日、下一雨日、所需物品、本人库存和报酬。先接单，再交物；接单不扣物，未交付的委托到期作废。其他角色可独立接同一期。

| 委托 | 交付 | 游戏币 | 首次额外奖励 |
| --- | --- | ---: | --- |
| 雨后收鳗 | 云斑鳗 × 1 | 6 | 学会熏鳗 |
| 桥头备菜 | 河湾萝卜 × 2 | 4 | — |

**期日。** 服务器游戏 Unix 毫秒除以 `daySeconds × 1000` 向下取整得到今日 `D`。每期 `P = farm.guide.orders.periodDays` 天，首日 `S = D − D % P`，可交付区间为 `[S, S + P)`。若 `S − 1` 是雨日，发雨后委托，否则发备菜委托。下一雨日取严格晚于今日的第一个配置雨日。当前日长 45 秒，P 为 1，天气按晴、晴、雨循环；`D % 3 == 2` 适合抛竿，紧接的 `D % 3 == 0` 可交鳗。GM 跨日用同一公式直接选当期，不累积漏做的订单。

**实机验收**

1. 码头修通后，雨天站在桥端 **(8, 6)**，选深水钓点 **(9, 6)**。看 `[data-deep-fishing-offer="cloud_eel"]`，抛竿并收竿。要交单并立即做菜，准备 **2 条云斑鳗和 1 原木**；原木取自 **(−4, 2)**。
2. 次日靠近守桥人，点击 `[data-spawn-key="guide"] .actor-target`。检查 `[data-village-orders][data-order-item="cloud_eel"]` 的 `data-order-start`、`data-order-deadline` 与 `[data-order-next-rain]`。点 `[data-order-accept]` 后可重登再点 `[data-order-deliver]`；状态应为“本期已交付”，云斑鳗少 1、币多 6，另一角色仍可接单。轮换后旧单不能交，下个雨后期可再交一次。
3. 到原菜圃 **(−5, −2)** 打开 `[data-farm-point]`，点 `[data-recipe="smoked_eel"] [data-farm-action="cook"]`。每次消耗 1 云斑鳗、1 原木，免币，背包增加 1 份熏鳗；私人挑战中可食用，最多回复 40 生命。

短测 `dotnet run --project code/tests/engine/TGame.EngineTests.csproj -- --village-orders`。覆盖两种订单、接单重登、缺料、截止、保存失败重试、跨 300 游戏日、角色隔离和真实制作。
