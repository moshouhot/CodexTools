# 项目规则

- 本项目是 Windows x64、.NET 10、WPF 的聚合工具；所有运行、构建和测试入口均不依赖 Python。
- 原三个项目不修改。账户数据格式及临期自动用券、未知状态和退出核对语义必须保留。
- `src/CodexTools.Desktop` 负责唯一 GUI / 托盘 / 生命周期；`src/CodexTools.Cli` 的 Hook / worker 独立运行，不受 GUI 单实例锁限制。提权安装在 GUI 锁之前分流。
- 共享安装 / 重启锁必须接入 `AccountManager` 的实际事务 gate；不能仅禁用按钮。
- `tools/build.ps1` 构建，`tools/verify.ps1` 离线验证，`tools/publish.ps1` 自包含文件夹发布。构建要求 0 警告 / 0 错误。
- 正常启动会使用真实账户目录，并可能沿用已启用的自动用券设置。验证使用 `--smoke --output PATH`，禁止以正常启动代替隔离测试。
- 不在测试中发送真实消息、使用真实用券接口、写全局 Hook / trust / 启动项或安装 AppX。真实接入与服务验收需用户明确授权。
- 通知按精确 thread-id / turn-id 去重；unknown 先落盘且不自动重发；仅主会话持久化 task_complete 可触发，SQLite 只读，状态锁使用 byte 0，与原格式兼容。
- 原账户 UI 回归保留 `App.xaml` 源资源读取；聚合生产入口只有 Desktop App。
