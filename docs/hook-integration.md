# Telegram 完成 Hook 接入范围

> 目录迁移（2026-10-08 已批准执行）：项目目录改为 `F:\Nextcloud\project\codex相关插件\CodexTools`。同一个 Stop 处理器的 `command` / `commandWindows` 已指向新目录下的 `CodexTools.exe`，对应 `trusted_hash` 使用实际运行时返回的 `currentHash` 更新，独立读回为 enabled、trusted。仅同步 `CodexTools` 启动项为新入口加 `--tray`；其他 Hook、信任项和启动项保持。Telegram 配置、凭据、模式文件哈希保持，未发送测试通知。备份与隔离验证见 `../artifacts/directory-rename-result.json`；下文为此前接入时的历史记录。

> 后续变更（单一 exe 合并，2026-10-07 已批准执行）：桌面外壳与通知入口已合并为项目根目录的 `CodexTools.exe`（console 子系统，按参数分发 GUI / CLI）。已安装的 Stop Hook 已重新指向该 exe，实际 Codex runtime 读回 `trusted`；迁移范围与哈希见 `../artifacts/hook-migration-result.json`。

状态：2026-10-05 用户明确批准后已应用并独立读回，`applied_verified`。`hook-migration-plan.json` 保留执行前的批准范围与哈希快照；当前执行结果见 `../artifacts/hook-migration-result.json`。

实际目标是 `%USERPROFILE%\.codex\hooks.json` 的 `hooks.Stop[0].hooks[1]`，原命令调用 `D:\python311\python.exe` 和原通知项目的 `capture_hook.py`。此处同时设置了 `command` 和 `commandWindows`，迁移必须同时替换，避免 Windows 继续执行旧入口。

已将该处理器的 command 与 commandWindows 同时替换为发布目录内 `CodexTools.Cli.exe hook`，保持 `async=true`、`timeout=3`，显式传入原通知项目 `.state` 与当前 Codex home。新命令使用 PowerShell 调用运算符和单引号路径，隔离测试已验证空格路径可执行。

同步 `%LOCALAPPDATA%\CodexTools\settings.json` 的 Telegram 数据目录，确保 GUI 与 Hook 使用同一状态。保持其他设置。原 `.state` 的 allowlist、凭据、entry-mode 和发送记录不搬动、不重写。旧模式当前为 notify，切换与信任完成后会沿用既有真实推送行为。

执行步骤（已完成）：

1. 核对 Hook 和发布文件哈希；有变化则重新读回范围，不能盲目套用旧计划。
2. 确认旧通知 worker 空闲；备份 Hook 和已有工具箱设置。
3. 只替换计划中的唯一处理器；更新工具箱目录设置；原子写入并独立读回，确认其他处理器与普通 notify 均保持。
4. 使用当前实际 Codex runtime 的 `hooks/list` 读取新处理器身份，按实际版本的信任流程处理；不猜测或自行计算信任项。再次读回唯一、enabled、trusted。
5. 如信任失败，保留明确未接入状态或按备份回退。未经另行授权，不发送手机测试消息。

开机启动项替换不在本次 Hook 接入范围内。原三个项目和可执行文件仍保留。

## 独立读回结果

- 当前实际 runtime：`%LOCALAPPDATA%\CodexLocalPatch\bin\0.160.0\codex.exe`。迁移前后均使用其独立 app-server 的 hooks/list，未重启用户 Codex 进程。
- 新入口唯一，enabled=true、trustStatus=trusted；信任哈希直接采用实际 runtime 的 currentHash，未自行计算。`config.toml` 仅替换该入口已有 trusted_hash；其他配置文本逐字保持。
- 其他 10 个 Hook 的完整 runtime 返回保持；普通 notify 配置保持。
- 发布 C# CLI 成功读取原 DPAPI 凭据，credentials_ready=true。原 4 个 allowlist 绑定、notify 模式及 config/credentials/entry-mode 文件 SHA256 保持。
- 工具箱设置已指向原 `.state`；未发送测试消息、未改开机启动项、未退出原程序。真实手机送达与既有长驻 Codex 会话是否即时重载，仍需后续实际事件验收。
- 回退材料：`C:\Users\Administrator.DESKTOP-4A6KNOF\.codex\backups\codex-tools-hook-20261005-134606-0f08889d`，包含原 hooks.json 与 config.toml；工具箱 settings.json 此前不存在。

核验脚本：`tools/inspect-hook-runtime.ps1` 与 `tools/verify-hook-migration.ps1`。后者只读实际配置、解密凭据并记录布尔结果，不发送消息。
