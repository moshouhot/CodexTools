# 凭据覆盖修复交付记录

本记录对应首次凭据修复候选的交付阶段；后续可见版本更新与部署现状见 [v1.0.1 说明](version-1.0.1.md)。

## 结果与使用

源码修复、离线回归和独立候选包验证已完成。根目录现用 `CodexTools.exe` 未替换，真实认证状态未测试或修改。

候选：`F:\Nextcloud\project\codex相关插件\CodexTools\artifacts\credential-candidate-20261025\CodexTools.exe`

候选为 Windows x64 自包含单 EXE，无 Python 运行依赖。启动候选的正常模式会使用真实账号目录及已有自动用券设置，不能把普通双击当成隔离验收；本轮只执行 `--smoke` 和隔离 CLI preview。

修复后的交互：同账号重新登录后，在卡片点击“应用已保存凭据”；如希望保留 Codex 当前内容，选择“保留当前凭据”。CAS 冲突留下的候选先从下拉框选取并保存到库，然后再应用。应用不自动重启已运行的 Codex 会话。

## 修复内容

- 用 R/S/共同基线三向判定替代无条件回写，保留正常真实侧刷新。
- 同账号应用不再先用旧真实凭据覆盖库；提交期间导入共享 Manager 的实际 gate。
- Store CAS 绑定邮箱和内容版本；查询来源指纹来自真正写入临时 home 的输入副本。
- 冲突保留双方，登录/导入 CAS 失败保留候选，GUI 提供选择及持久暂缓。
- v2 恢复按完整指纹判定；旧事务不按邮箱猜测完成，新增显式保留当前文件的归档出口。
- 独立持久归档进度标记覆盖四个中断点，第三份外部内容不被盲目回滚覆盖。

设计与明确兼容调整见 [实现设计](credential-overwrite-fix-design.md)。事故记录的标题、表格和结论已统一标注登出参数调用的证据缺口，不再把自述当成独立确认。

## 验证证据

| 检查 | 实际结果与输出 |
|---|---|
| `tools/build.ps1` | 0 警告、0 错误；`artifacts/credential-fix-20261025/build.log` |
| `tools/verify.ps1` | 全部通过；含新增 30 条凭据回归、既有账号/用券/通知/更新回归；`artifacts/credential-full-verify.log` |
| 新增生产 GUI 测试 | 应用、保留当前、候选保存、恢复归档均经绑定命令、有 Owner 的默认“否”确认及文件读回；`artifacts/credential-ui-final.log` |
| UI 渲染 | `artifacts/credential-ui/`，已查看待处理、候选和恢复图；100%/150% 为比例渲染，不是物理 DPI 切换 |
| 聚合 Shell smoke | 4 页面，`binding_errors=0`、`network_calls=0`；`artifacts/shell-summary.json` |
| 候选 `verify-published.ps1` | 仅 Windows System32 PATH 下 GUI smoke 与隔离 CLI preview 通过；自包含、单 EXE、无 Python；候选内 `published-summary.json` |
| 格式门禁 | 最后保存后对本次交付的支持类型逐文件审查，结果见 `artifacts/credential-fix-20261025/format-audit.log`；`.cs` 不在该审查器覆盖范围，使用构建和回归检查 |

生产源码验证完成后直接从同一工作副本发布，发布日志保存在 `artifacts/credential-fix-20261025/publish.log`；发布后没有再修改生产源码。后续只改善 UI 测试截图捕获和文档，最终 UI 测试另行通过。

候选 EXE 大小：77575892 字节。
发布清单 SHA-256：`C046D88058D3601288C20A2198F1FFC748B5CDE4BB00631055588010101C8153`。
这用于确认验证的是该候选；没有对原 EXE 与历史源码作对应性推断。

## 备份与回退

修改前快照：`F:\Nextcloud\project\codex相关插件\_backups\CodexTools-20261025-171947`。
178 个文件、78,931,973 字节，含原 EXE；排除可再生目录，复制完整性逐文件验证。
原 EXE 与快照逐字节相同；项目原发布 manifest 在候选验证后已恢复，候选的新 manifest 随包保留。

项目源码范围的变更清单：`artifacts/credential-fix-20261025/changes.json`。它对照实施前快照，排除 `bin/obj/artifacts/publish/.git`，不声称审计了这些生成目录的全部变化。
回退时仅按清单恢复修改文件、移走新增源码；不要全目录覆盖，也不要用项目快照恢复真实账号数据。现用 EXE 未替换，本轮无需二进制部署回退。

## 实际边界

真实账号登录、服务端会话有效性和真实用券没有验证。候选通过不表示现用根 EXE 已更新；部署、关闭现用进程、替换根 EXE 和真实账号验收仍需单独的明确授权。
内部串行化限于同一 Manager 管理的写入口，不承诺约束外部 Codex 写入。无法确认的第三份内容保留现场并锁定恢复，而不是自动选边。
