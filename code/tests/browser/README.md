# C05 浏览器走查

从仓库根目录运行，需要 .NET 10、Node、Playwright 和本机 Chrome。Playwright 已在项目可解析的 node_modules 中时，可跳过 NODE_PATH 设置。这台验收机的命令如下。

```powershell
dotnet publish code/client/app/TGame.Client.csproj -c Debug -p:PublishTrimmed=false -p:WasmBuildNative=false
dotnet build code/tests/engine/TGame.EngineTests.csproj -c Debug
$env:NODE_PATH = "$env:USERPROFILE/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules"
node code/tests/browser/acceptance.cjs
```

附加 `--smoke` 可运行单账号注册、登录、建角、入场、W 移动和松键检查。完整模式使用两个独立浏览器 context，核对彼此可见、移动方向、失焦停止、副本隔离、回到同一主场景及刷新后登录原角色。一次进本在出站时携带旧版本以取得真实 Gate 拒绝回执，另一次暂缓出站以检验加载时按键。计时、坐标及截图都来自运行当次的浏览器。

脚本启动专用子进程并打印同源 HTTP 地址，结束后经 stdin 请求正常停机。需要手动打开客户端时，可在完成上述构建后独立启动夹具。

```powershell
dotnet build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll --browser-host build/publish/TGame.Client/debug/wwwroot 600
```

打开 `C05_URL` 后面的地址。六个角色各自拥有 IoC 容器和逻辑线程，节点通过 MemoryPeerConnection 握手，场景使用配置发布，Router 实际登记实体。账号、档案和发现使用本轮内存数据。Kestrel 绑定随机回环端口，最多运行 600 秒。

每轮在系统临时目录创建独立的 `TGame-C05-*`，也可以把 `C05_OUTPUT` 设为已有的输出父目录。`result.json` 记录运行模式与结果，`events.jsonl` 记录相对毫秒、操作、双连接、已筛选的浏览器控制台与服务器回执；按阶段和浏览器命名的 PNG 与时间线中的 image 事件对应。证据只提取所需字段，截图遮蔽输入框。脚本以退出码 0 表示通过。

## C06 玩法回执

在已经整合 UII、INT01、INT02、UIQ、UIB 和对应怪物战斗实现的工作树，用上面的命令重新发布 WASM 并构建测试宿主，然后运行以下入口。它单独启动一套最长 300 秒的夹具、一个新浏览器 context 和一个新角色。

```powershell
node code/tests/browser/gameplay.cjs
```

脚本通过 WASD 走近浏览器实际可见的资源、NPC、怪物并操作页面按钮。它同时核对采集结算与角色背包、对话事件与服务器任务进度、攻击回执与命中后生命值。`TGame-C06-*` 下的截图和 JSON 使用与 C05 相同的相对时间和字段筛选规则。
