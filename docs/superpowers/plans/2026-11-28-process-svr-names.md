# 进程 Svr 命名实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 所有进程类型统一追加 Svr，实例保留从 1 开始的编号，脚本和控制台均使用 LoginSvr1.exe 形式。

**Architecture:** 直接重命名 ProcessType 成员，继续由 ServerProcess.FormatName 派生实例名。同步配置、调用方、启动入口及测试，不增加映射或兼容分支。

**Tech Stack:** C# / .NET 10、YAML、PowerShell 7、BAT、WPF。

**Spec:** 用户已确认的本会话评估方案及实施指令（2026-11-28）。

## Global Constraints

- 复用 review-1128 分支，完成后在此提交，不自动合并或推送。
- 类型为 GateSvr、LoginSvr、BaseSvr、SceneSvr、RouterSvr、DBMgrSvr、ProfileSvr、GMSvr。
- 不改业务协议、存储名称、通用框架类型或项目名。
- 同步现行规范说明；不改 docs/代码详解/ 和历史设计记录。
- 只做相关编译与短时专项检查，不运行完整测试或外部服务联调。

## Review Focus

- PowerShell 从脚本文件名提取类型，BAT 与 PS1 必须成对重命名。
- 控制台启动、恢复和停止使用同一个可执行文件名。
- 枚举之外的配置键、测试字符串、PowerShell 属性引用不可遗漏。
- 旧名称必须被现有严格解析拒绝，不保留别名。
- 运行组中的可执行文件代表启动槽位，实际实例编号仍由 ZooKeeper 分配。

## Task 1: 完成统一重命名

**Files:** ProcessType.cs、Program.cs、ServerConfiguration.cs、ProfileStore.cs、process.yaml、ServerInstance.cs；8 对 Start<Role> 入口；相关引擎、控制台和脚本测试；AGENTS.md、code/AGENTS.md、code/agents/ 与现行操作说明。

**Interfaces:** 保留现有 ServerProcess.FormatName、ParseType、TryParse 接口；类型字符串统一追加 Svr，ExecutableName 使用 SlotName + ".exe"。

- [x] 调整既有名称解析和控制台身份测试的预期，确认旧实现无法满足新命名。
- [x] 重命名枚举及引用，更新配置和脚本文件名，移除控制台额外的 Server 后缀。
- [x] 同步测试字符串及现行说明，明确旧运行组停止后创建新组。
- [x] 运行引擎 --configuration、--logging，控制台 --state-only，脚本 -StartupOnly；检查 diff 和旧名称残留。
- [x] 审查本次 diff，核对受保护目录未变更；与实现一并提交。

## 执行记录

- 用户已授权直接执行；按项目规范复用当前非 main 分支。
- 复用现有专项测试，不新增测试框架或测试入口。
- 旧实现的 --configuration 拒绝 RouterSvr123；--identity-only 无法按去掉 Server 后缀的文件名恢复进程，均按预期失败。
- 修改后 --configuration、--logging、--state-only 和 Test-ServerScripts.ps1 -StartupOnly 均通过，相关项目在专项运行时完成编译。未执行完整测试或外部服务联调。
- 独立只读审查未发现实现问题，发现代码阅读指引仍有旧名称示例；README 将该页作为现行入口，因此仅同步名称，保留阅读确认和进度记录。
- docs/代码详解/、业务协议、存储配置和历史设计记录均未修改；git diff --check 通过。
