# LIFE10 炉灶料理

在河湾菜圃（−5，−2）的炉灶投入 1 鸡蛋和 1 青荚豆，得到 1 份豆角煎蛋。母鸡吃 1 草料后换日产蛋。入门包有 1 颗青荚豆种，另购每颗 5 游戏币；青荚豆生长 2 个浇灌日，一次收获 3 个豆。做菜免收游戏币。

从河湾入口（0，2）进入私人副本，第二波芦泽守卫出生在（1，3），重击伤害 50。角色生命上限 100；受伤后在血条旁点「吃豆角煎蛋」，消耗背包 1 份，最多回复 30。满血和倒地时禁用。服务端检查挑战归属与当前入场，背包扣减和回血分别去重。

## LIFE11 接口

在 `farm.yaml` 的 `farm.meals` 下按食谱 ID 配置 `productItem`、`ingredients`（物品 ID 到正整数数量）、`healing`。省略 `unlockKey` 即默认会做。守桥人鱼汤使用 `unlockKey: bridgekeeper_fish_soup`，由 LIFE11 配置产物与材料。奖励发放时在 Player 的同一次保存中调用 `UnlockRecipe("bridgekeeper_fish_soup")`，持久化字段为 `PlayerAttributes.recipe_unlocks = 92`。解锁只限制烹饪。

短测入口为 `--cooking-meal`。浏览器检查 `[data-cooking-stove] [data-recipe="bean_omelet"] [data-farm-action="cook"]`、`[data-eat-meal="bean_omelet"]` 和 `[data-player-hp]`。
