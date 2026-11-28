# Codex 工具箱 v1.0.1

发布日期：2026-10-25。此版本包含凭据覆盖修复，并让用户直接识别运行版本。

## 用户可见变化

- 窗口标题：`Codex 工具箱 v1.0.1`。
- 左侧底部：`v1.0.1 · 本机工具`。
- 托盘悬浮提示：`Codex 工具箱 v1.0.1`。
- EXE 文件属性：产品版本 `1.0.1`，文件版本 `1.0.1.0`。

以上界面文案从桌面项目的程序集版本统一读取，不再各处硬编码。以后修改 `src/CodexTools.Desktop/CodexTools.Desktop.csproj` 的 `Version` 会同步更新这些显示；Windows 应用 manifest 的 identity 版本本轮同步为 `1.0.1.0`。

同账号应用、三向凭据同步、条件写回与可重启恢复归档的行为见 [凭据修复设计](credential-overwrite-fix-design.md)。

## 产物与验证

新版单 EXE：`F:\Nextcloud\project\codex相关插件\CodexTools\artifacts\CodexTools-v1.0.1\CodexTools.exe`。

- `tools/verify.ps1` 通过，构建 0 警告、0 错误；包含 30 条凭据回归和既有离线测试。
- Shell smoke 新增窗口版本、侧栏可见性与托盘版本断言，均与程序集元数据一致；`network_calls=0`、`binding_errors=0`。
- 已查看实际账户页渲染，左侧 v1.0.1 清晰可见。
- `tools/verify-published.ps1` 对本次候选通过，仅 System32 PATH 下 GUI smoke 和隔离 CLI preview 可运行；发布后独立读取 EXE 属性确认为上述版本。
- 日志：`artifacts/version-1.0.1/verify.log`、`publish.log`、`verify-published.log`；候选目录保留发布清单和验证摘要。
- 最终支持类型格式审查见 `artifacts/version-1.0.1/format-audit.log`。C#、csproj 和 manifest 不属于该审查器支持扩展名；后两者另经 XML 解析，代码由构建和 smoke 覆盖。

## 部署状态

新版已生成，但未覆盖根目录程序。检查时根目录程序为产品版本 `1.0.0` 且正在运行；本轮没有关闭进程、替换现用文件或普通启动新版。
此前根目录替换操作被执行策略拒绝，未改用其他方式绕过。实际部署仍需在允许替换的执行环境中完成；本轮验证不触达真实账号数据。
