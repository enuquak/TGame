# 限时采集与结榜邮件验收

## 本机短测

从仓库根目录运行。Mongo 用例启动独立的本机 mongod，使用随机端口、临时数据库目录和一次性凭据；退出时回收进程与目录。参数是本机实际安装的 mongod 可执行文件。

```powershell
dotnet run --project code/tests/engine -- --activity-mongo "C:/Program Files/MongoDB/Server/8.3/bin/mongod.exe"
dotnet run --project code/tests/engine -- --activity-server-time "C:/Program Files/MongoDB/Server/8.3/bin/mongod.exe" 2181
dotnet run --no-build --project code/tests/engine -- --gate-websockets
dotnet build code/client/app
```

Mongo 用例通过 Base 的真实采集结算写入三个角色，检查确认顺序、重复 SettlementId、个人积分和跨页快照；关闭维护实例跨过截止，再用同一期号但不同奖励配置恢复。它还重建“邮件已投、发送标记未写”的数据库状态，核对原邮件 ID、已领取标记、背包数量及实际 Gate→Base→DBMgr 路由。WebSocket 短测验证未选角请求、伪造 owner 和提交 score 均被拒绝。

`--activity-server-time` 在随机 ZooKeeper 目录和临时 MongoDB 中运行。它让两个 DBMgr 同时结榜，暂停一笔已经取时的采集并将其放行到下一期。首期两人各 20 分，先达到该分数者收到 5 份木材。中间整期跳过，下一期以 28 分和 7 分结榜，第一名收到 3 份木材。测试还会在维护进程运行时快进，直接从 MongoDB 核对离线邮件。

## 用三名真实角色走一次

1. 复制 `code/server/config` 到本轮独立目录。采用隔离的 Mongo 测试库，或在副本的 ops.yaml 为实体存档、账号和角色使用三组独立集合名；榜期、积分、冻结行和邮件集合随角色集合隔离。并行运行两套服务时也应使用各自的 ZooKeeper 发现目录。启动前通过现有隧道和 DBMgr 凭据连接测试环境。
2. 在副本的 activities.yaml 使用下例。用该运行组的 `GMSvr time` 查询服务器 UTC，将示例窗口设在一分钟后，持续五分钟。每轮验收换期号。为了便于三角色连续采集，可以只在副本的 scene.yaml 把 MainWorld/shoal 容量改成 8，保留 fish 和每次产量 1。默认长期样例仍保存在仓内原配置。

   ```yaml
   activities:
     river-harvest:
       qa-round-1:
         name: 河湾短窗采集
         startUtc: "2026-12-06T08:00:00Z"
         endUtc: "2026-12-06T08:05:00Z"
         itemId: fish
         pointsPerUnit: 10
         rewards:
           - { throughRank: 1, itemId: wood, quantity: 5 }
           - { throughRank: 3, itemId: wood, quantity: 2 }
   ```

3. 在验收终端设置 `TGAME_SERVER_CONFIG` 指向副本 server.yaml 的绝对路径，执行 `dotnet publish code/client/app -c Debug`，再运行 `tools/scripts/StartAll.bat`。打开 Gate 的 `BROWSER_LISTEN` 地址，使用三个独立浏览器会话登录角色甲、乙、丙。网页查收附件需要一并集成 MAIL03 的邮箱面板。
4. 开始前由甲采一次鱼，刷新活动应显示“未开始”、零分。开窗后依次让乙、甲、丙各采一次。用不同角色查看榜单，预期均为 10 分，顺序为乙、甲、丙，每个人的“我的积分”与该行一致。再让丙采一次，预期丙 20 分榜首、乙第二、甲第三。木、草以及邮件附件入包均不会给 fish 活动加分。
5. 截止前让全部采集获得结算回执。用同一测试组的 `GMSvr time set` 将服务器时间调过截止点。重新打开榜单，预期名次为丙、乙、甲。再采鱼仍正常入包，已结束的榜单保持原分数。用相同的库、ZooKeeper 发现目录和配置重启后，旧的活动中游标需要刷新到最终榜。
6. 确认丙收到 5 份木材，乙和甲各收到 2 份，每人本期一封系统邮件。领取后重登、刷新邮箱并重启 DBMgr，原邮件及领取状态保留，背包不重复增加。发奖从冻结行恢复，检查时给维护任务一个轮询周期（3 秒）。

## 运行契约

榜期使用服务器 UTC 的左闭右开区间。新增采集先在角色存档登记，再取得服务器时间。库存和回执在同一次版本条件写入中生效，`gameAt` 确定归期，MongoDB 分配的 `order` 决定同分先后。旧收据沿用原有的 `at`。榜单扫描前会给在途写入设置时间下限，持有旧样本的采集会重新取时提交。DBMgr 按期号和原始 SettlementId 保存积分，重启后可从回执补齐。同分先比较达到该积分的确认顺序，再比较角色 ID。客户端查询的角色由 Gate 会话和 Base 的当前控制权决定。

期号首次登记时固定时间、物品、倍率和奖励档位。调整规则请发布新期号，保留历史附件物品的目录定义直至领取结束。结榜时从开始时刻复核全部已确认事实，逐人写入最终行后才发布冻结标记。每个获奖角色的邮件 ID 为 `activity/{榜单}/{期号}/{PlayerId}`，实际附件复用 MAIL02 的投递与领取路径。默认配置开放至 2036-01-01 UTC。
