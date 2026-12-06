# 河湾菜圃与出货箱

在主世界用 WASD 走到河湾菜圃（−5，−2）附近，按 E 打开自己的四块田。每个角色可以领一次起步种子，包括两粒河湾萝卜种子和一粒青荚豆种子。浇水后，地块在下次换日时生长一天。试玩配置每 45 秒换日，面板显示倒计时。

| 作物 | 需要浇水的天数 | 每次收获 | 单件出货价 | 每粒种价 |
| --- | ---: | ---: | ---: | ---: |
| 河湾萝卜 | 1 | 1 | 7 币 | 3 币 |
| 青荚豆 | 2 | 3 | 5 币 | 5 币 |

## 单项代码评审

下表按依赖排序。每个链接都打开该提案相对上一提案的单次提交差异。[提案拆分](../superpowers/plans/2026-12-06-river-farm.md)

| 提案 | 改动 | 评审链接 |
| --- | --- | --- |
| FARM01 | 菜圃位置、日长、作物和物品配置，共享业务协议 | [配置与协议](https://github.com/enuquak/TGame/commit/addd93dc1da1bce51330a26973e6bd82a1f6d2b6) |
| FARM02 | 角色私人地块、起步种子、浇水、跨日生长和收获入包 | [种植与存档](https://github.com/enuquak/TGame/commit/ec5054159c294f35eb46f67ce42ebced89f7f5f7) |
| FARM03 | 出货锁定单价、次日结款和买种扣币 | [出货与买种](https://github.com/enuquak/TGame/commit/9d43c84b7a16efc06638f229b4244c3ad7a8ade3) |
| FARM04 | 主世界菜圃标记，以及角色、场景访问版本和距离校验 | [场景接入](https://github.com/enuquak/TGame/commit/cbcac017f6cdc9d105a1214a430bb13e3962b822) |
| FARM05 | 地图入口、四块田的状态、键鼠操作与换日刷新 | [玩家界面](https://github.com/enuquak/TGame/commit/98327709ebe737245b74d5694b62b978e0a2c160) |

## 浏览器验收

Chrome 通过 Gate 连接实际运行的服务，在独立的 ZooKeeper 命名空间和 MongoDB 测试数据中注册角色。验收把每个游戏日缩短到 8 秒。玩家领种，播下一粒萝卜种子并浇水。一个游戏日后，收获的一颗萝卜出现在背包里。[成熟地块](evidence/river-farm/ready.png)

| 操作 | 从客户端与服务端回执核对的结果 |
| --- | --- |
| 将萝卜放入出货箱 | 背包扣除 1 颗萝卜，可用 0 币，待结算 7 币 |
| 返回登录，刷新页面，以原角色再次进入 | 二号田仍有当天播下的幼苗，仍未浇水，待结算仍是 7 币 |
| 进入下一个游戏日 | 7 币进入可用余额，待结算归零 |
| 买一粒萝卜种子，再打开背包 | 扣除 3 币，余额剩 4 币，背包中的萝卜种子从 0 粒变成 1 粒 |

[出货面板](evidence/river-farm/shipping.png) · [重登后的幼苗](evidence/river-farm/restored.png) · [逐步回执](evidence/river-farm/result.json)
