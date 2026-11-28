# 验收证据

2026-10-05，Windows x64。

- Release 全解决方案构建：0 警告、0 错误；`artifacts/build.log`。
- 最新账户回归：50 项通过；`artifacts/CodexAccountManager.SmokeTests.log`。包括自动用券 89/90/91 边界、未知结果、持久化 UUID、重启恢复、自动/手动竞态及退出等待。
- 原账户 UI：设置、重置券弹窗、100%/150% 渲染、忙状态与生命周期通过；`artifacts/CodexAccountManager.UiSmoke.log`。
- C# 通知核心：55 项隔离验证通过；`artifacts/notifications-summary.json`。新增跨进程同 turn 仅尝试一次、PowerShell 实际执行准备好的带空格路径 Hook 命令、精确 commandWindows 键名。
- 聚合 UI：四页、合成账号/对话、100%/150%、页面 VM 保留、实际账号切换阻塞/恢复、托盘左右键、退出通过；0 binding error、0 HTTP call；`artifacts/shell-summary.json`。
- win-x64 自包含发布：在 PATH 仅含 Windows System32 的进程中运行发布 GUI smoke 和 CLI preview，使用本地 native SQLite 3.53.4；0 Python 文件，runtimeconfig includedFrameworks 与发布清单 SHA256 读回通过；`artifacts/published-summary.json`。
- 原三个项目导入源文件逐个 SHA256 复核：104 个快照条目，无漂移。新项目未修改原项目。

已验证隔离行为、发布运行及以下实际 Hook 接入。真实 Telegram 手机送达、真实账号服务/用券、UAC AppX 安装、Windows 真实登录自启、真实三对话路由及既有长驻 Codex 会话即时重载尚未验收。

用户明确批准后，真实 Hook 接入完成：唯一旧 Telegram Stop 处理器的 command 与 commandWindows 替换为发布 C# CLI，工具箱使用原 `.state`。实际 runtime hooks/list 独立读回 enabled=true、trustStatus=trusted；其他 10 个 Hook 返回保持，config.toml 除实际 runtime 返回的新信任哈希外逐字保持。原 config/credentials/entry-mode SHA256 保持，发布 C# CLI 读回 DPAPI credentials_ready=true、4 个绑定、notify 模式。未发送手机测试消息，未修改启动项。执行结果与备份位置见 `artifacts/hook-migration-result.json`，前后 runtime 返回见 `artifacts/hook-runtime-before.json`、`artifacts/hook-runtime-after.json`。批准前快照 `hook-migration-plan.json` 保留作为基线。

Oracle 最终独立审查：request_id `codex-tools-final-20261005-01`，结论 PASS，无阻止候选交付的必要修复项；全文见 `oracle-final-review.md`。主 Agent 从 MCP 审计 SQLite 只读复核到实际 set_active_project 与两次 get_active_project，路径准确、rebound=false、session_scoped=true；主 Agent 自身未调用这些 MCP 绑定工具。证据见 `artifacts/oracle-mcp-audit.json`。审查保持当前网页模型和 Extra High，仅源代码与发布候选通过，不包含上述真实服务验收。
