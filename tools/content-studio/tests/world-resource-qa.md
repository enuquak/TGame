# 世界资源编辑器验收

制作台使用宿主 SKED01（`1a5ce78`）提供的“世界资源”导航和 `/api/sections/world`。编辑模块为 `wwwroot/world-resource.js`，导出 `mount(root, ctx)`。宿主把 `scene.yaml` 的 `scenes` 和物品、任务、地图边界交给模块，沿用工作区指纹、候选配置校验和原子保存。

## 河岸鱼群

从仓库根目录启动制作台，以一个**尚不存在**的路径作为隔离草稿目录。

```powershell
dotnet run --project tools/content-studio -- --config code/server/config/server.yaml --draft C:/Temp/tgame-river-qa
```

1. 打开“世界资源”并选 MainWorld。点“导出已发布版本”留存 V1。在“绘制区域”模式从 `(-4,-2)` 拖到 `(6,3)`，将区域命名为“河岸”。地图的上方是正 Y，编辑格边长为 8。
2. 从 `(5,1)` 拖动原有鱼群到 `(-1,1)`。在“所属区域”选河岸，核对放置 key 仍为 `shoal`，采集任务显示 `meet_guide` 的第 2 步。撤销与重做应保留 key。归属选择和移动各占一步撤销。
3. 保持鱼群选中，预演同时采集 2 次。第 0 秒成功 1 次，剩余 0；到期前 1 秒仍为空；到期（20 秒）回到 1 份、轮次 2。选择 pine，模拟采 1 次，查看 30 秒时应剩 2 份。
4. 点击“新建鱼”，使用默认 fish 产物，在地图 `(1,1)` 放置并绑定河岸。切到 FirstDungeon，定位同名 shoal，应仍在 `(-4,-2)`。切回主世界，可以先“保存本机草稿”，再“校验并发布配置”。
5. “导出已发布版本”保存 V2。相同版本重复导出 SHA-256 相同。载入 V1 会显示该场景资源改动，可撤销，确认发布才会影响配置。区域、模板及放置身份由场景名和对象 key 共同确定；编辑格编号、显示名和坐标可变。
6. 打开两个页面后在第一个页面发布，再从过期页面保存，应看到版本冲突。在地图上把点移到阻挡格 `(3,-3)` 应提示场景、key、坐标并拒绝发布。已经发布的配置仍可读取。

## 短测入口

```powershell
node --test tools/content-studio/tests/world-model.test.mjs
dotnet build tools/content-studio
dotnet build code/tests/engine
node tools/content-studio/tests/world-publish.mjs
```

发布检查会在系统临时目录创建一套配置，通过真实制作台 HTTP 接口发布上述河岸场景，检查旧指纹冲突及无效物品引用被拒绝，再调用 Scene 居民初始化和库存逻辑。可向脚本传入组合构建的 `ContentStudio.dll` 绝对路径。

也可对第 4 步**人工发布的目录**运行同一个服务器断言。

```powershell
dotnet run --no-build --project code/tests/engine -- --world-resource-qa C:/Temp/tgame-river-qa/server.yaml
```

服务器从启动时的 ServerConfiguration 创建场景及独立库存。验收同时持有原配置和发布配置，分别创建原主世界、新主世界和副本。旧鱼群保持原位置和耗尽状态；新主世界使用发布位置和模板，真正执行两次同轮采集及 19/20 秒边界；同名副本鱼群保持满库存。实际部署由新启动的场景进程读取发布版本，在运进程继续使用启动快照。
