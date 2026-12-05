# TGame 本机内容制作台

仓库根目录执行 `dotnet run --project tools/content-studio`，打开终端打印的本机地址。默认向上查找 `code/server/config/server.yaml`，页面侧栏显示实际路径。指定端口、复制到新的草稿目录可用以下命令。

```powershell
dotnet run --project tools/content-studio -- --config ./code/server/config/server.yaml --draft C:/Temp/tgame-draft --port 5188
```

发布后可在任意目录运行 `dotnet C:/studio/ContentStudio.dll --config C:/repo/code/server/config/server.yaml`。仅监听 IPv4 loopback。草稿可用同一入口再次打开。

## 编辑模块

在 `wwwroot/story.js` 导出 `mount(root, ctx)`；剧情导航会自动加载该文件。固定分区名为 monsters、encounters、levels、stories。GET `/api/sections/{分区}` 返回 `{data,version,refs}`，data 是根字段内部的映射，refs 提供 dungeons（场景名数组）、templates（模板映射）。编辑原记录时保留其余属性；调用 `ctx.changed()` 标记草稿，可设 `ctx.validate` 在保存前检查并抛出可读错误。宿主保存按钮或 `await ctx.save()` 发送 PUT 到同一路径，正文为 `{version,data}`，成功返回新快照。409 表示磁盘版本变化，422 表示校验失败。

保存前复制同目录 YAML，以真实 ServerConfiguration 加载完整候选入口，仅原子替换选中分区文件。运行时需要已支持该根字段且入口已 include 对应文件。修改分区时 YAML 输出可能重新排版并移除注释；其他文件保持原字节。
