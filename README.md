# Codex 工具箱

纯 C# / .NET 10 / WPF，统一账户管理、更新管理、Telegram 通知。左侧切换功能，页面保留各自状态，共用一个窗口和托盘。Windows x64 自包含发布，运行不需要安装 .NET 或 Python。

项目目录现为 `F:\Nextcloud\project\codex相关插件\CodexTools`。2026-10-08 改名后，Telegram Stop Hook、对应信任记录和工具箱启动项已同步到新路径；迁移备份与验证见 `artifacts/directory-rename-result.json`。历史迁移材料保留当时的原路径。

## 启动

打开项目根目录的 `CodexTools.exe`（单一自包含可执行文件，运行不需要安装 .NET 或 Python）。桌面外壳与完成通知 Hook 是同一个 exe：无参数启动 GUI；`hook` / `worker` / `test` 等命令走 CLI。

- 原账号管理器仍在运行时，先从它的托盘退出；工具箱共用其账号单实例锁，防止两个程序同时操作账号。
- 账户模块直接沿用 `%LOCALAPPDATA%\CodexAccountManager` 数据及当前 Codex `auth.json`。保持最新临期自动用券设置；若原设置已启用，正常启动后调度也会启动。
- 关闭窗口是否驻留，沿用账户设置中的“关闭时最小化到托盘”；托盘菜单“退出工具箱”会等待正在进行的用券核对与安装操作。
- 账户页与托盘的“启动 / 重启 Codex”支持关闭后直接启动；Codex 正在运行时先确认，再关闭并重新打开。确认框绑定主窗口，从托盘发起时会显示主窗口；待确认时再次打开工具箱会激活弹窗，点击“否”或关闭弹窗会取消，退出工具箱也会取消待确认操作。确认前账户事务暂停；启动请求发出后，最多等待 30 秒确认 Codex 桌面窗口。显示“启动状态待确认”时先检查 Codex 窗口，避免重复点击。操作各阶段与最终结果记录在 `%LOCALAPPDATA%\CodexAccountManager\logs\app-日期.log`，可按 `operation_id` 对照。
- 更新页面同时显示“应用版本（关于）”与“Windows 包版本”。点击立即更新时重新核对目标；Codex 正在运行才弹出退出确认，未运行直接请求 UAC 校验。`Servicing` 可进入退出后等待流程，最多等待 30 秒，仅包状态为 `Ok` 时注册。安装、重启与所有账户操作共用账户事务锁。
- 更新结果保留在“上次更新”中；“查看更新日志”打开本次操作的阶段日志，默认目录 `%LOCALAPPDATA%\CodexUpdateManager\logs`。版本来源、权限说明与验证边界见 [更新诊断](docs/update-diagnostics.md)。
- `--tray` 静默启动。开机自启由统一入口管理，原三个启动项不会被自动删除。

## Telegram 数据与接入

新通知目录默认 `%LOCALAPPDATA%\CodexTools\telegram`。设置页可选择原通知项目的 `.state` 目录，继续使用原绑定、去重记录和同一 Windows 用户的 DPAPI 凭据。选择目录不移动文件、不安装 Hook。

GUI 与 CLI 共用 C# 核心。按精确 thread-id 绑定，只认主对话相同 turn-id 的持久化 `task_complete`。发送前先持久化 unknown；结果未知不自动重发。界面退出不关闭已接入的独立通知入口。普通 Codex 通知与 Telegram 独立。

2026-10-05 经用户批准，本机 Telegram Stop Hook 已切换到发布的 C# CLI，工具箱已选择原通知项目 `.state`。2026-10-07 合并为单一 exe 后经用户再次批准，Hook 入口已重指向根目录 `CodexTools.exe`；实际 Codex runtime 读回唯一入口 enabled、trusted，保留原绑定、凭据与 notify 模式。普通 notify、其他 Hook 和开机启动项保留。迁移范围与备份见 `docs/hook-integration.md`，执行证据见 `artifacts/hook-migration-result.json`。尚未发送手机测试消息，真实送达未验收。

凭据通过 GUI 保存，或 CLI `configure` 从 stdin JSON 读取，避免放进命令行。CLI `event` / `replay` / `test` 默认预览；`--send` 才真实发送。

## 开发与验证

需要 Windows 和 .NET 10 SDK；没有 Python 构建或测试步骤。

```powershell
pwsh -NoProfile -File tools/build.ps1
pwsh -NoProfile -File tools/verify.ps1
pwsh -NoProfile -File tools/publish.ps1
pwsh -NoProfile -File tools/verify-published.ps1
```

`publish.ps1` 在项目根目录生成单一自包含可执行文件 `CodexTools.exe`（先发布到暂存目录再复制，因为 WPF 标记编译不能直接输出到项目根）。`verify-published.ps1` 在仅含 System32 的 PATH 下验证该 exe 的 GUI smoke 与 CLI 预览，并校验 SHA256。

`verify.ps1` 清除进程内真实服务测试开关，使用合成账号、伪造 HTTP、临时 SQLite 和隔离状态；不会使用真实重置券、发 Telegram 消息、安装 Codex 更新或改全局启动项。GUI smoke 会短暂创建测试窗口、渲染 100% / 150% 图片。

模块：`CodexTools.Desktop` 统一生命周期并承载唯一入口 `EntryPoint`；`CodexTools.Cli` Hook / worker / CLI 逻辑（编译为库，由入口按参数分发）；`CodexAccountManager` 原账号服务及页面；`CodexUpdateManager` / `.Core` 原更新实现；`CodexTelegramNotifier` 通知页面；`CodexTools.Notifications` C# 核心。

原三个项目未修改。导入基线与 SHA256 记录在 `docs/source-snapshot.json`；账户基线包含 2026-10-05 的临期自动用券更新。
