# Synapse · 测试与发布验证报告

- 测试日期：2026-12-26（Asia/Shanghai）
- 构建环境：Windows x64 / .NET SDK 8.0.419 / Git 2.48.1.windows.1 / Node v24.14.1
- 测试框架：xUnit 2.9.2 (`tests/Synapse.Tests/Synapse.Tests.csproj`, Release 配置)

## 1. 自动化测试结果（11 / 11 全部通过）

| 测试项 | 覆盖验收点 | 结果 | 耗时 |
|---|---|---|---|
| `PathSecurity_BlocksTraversalUncDeviceAndCrlf` | `..` 越界、UNC、设备路径、CRLF、中文与空格路径 | 通过 | 3 ms |
| `PathSecurity_RedactsSecretsAndFlagsInjection` | Bearer / API key / sk-* / 邮箱脱敏与注入标记 | 通过 | 2 ms |
| `TaskStateMachine_RejectsFailedToAccepted_AndSeparatesMergedPublished` | 禁止 `Failed→Accepted`、`Merged` 与 `Published` 分离 | 通过 | <1 ms |
| `CrashRecovery_MarksRunningTasksAsInterruptedUnknown` | 重启恢复将 `Running` 标为 `InterruptedUnknown`，不自动重发 | 通过 | 877 ms |
| `AtomicClaim_AndFileScopeConflict_WorkCorrectly` | 乐观锁单持有人认领、文件范围重叠阻断并发 | 通过 | 737 ms |
| `WorkspaceProvision_CleanUsesWorktree_DirtyCreatesIsolatedSnapshotWithoutTouchingSource` | 干净仓 worktree、dirty 仓隔离快照且源哈希不变 | 通过 | 2 s |
| `CodexRateLimitsParser_AndCodeBuddyUsageDedup` | Codex 5h/7d 窗口与推导剩余%、WorkBuddy `usage_update` 去重与忽略 `snapshot` | 通过 | 33 ms |
| `BudgetGuard_AndHopGuard_AndSelfReviewBan` | 空预算/过期额度阻断、hop>3 阻断、消息去重、禁止自审、人类验收流转 | 通过 | 757 ms |
| `McpServer_EnforcesScopedTokenAndPreventsCrossProjectLeak` | MCP `initialize`/`tools/list`/`tools/call`、身份绑定令牌、跨项目拒绝 | 通过 | 1 s |
| `Performance_1000Messages_50Tasks_UnderReasonableTime` | 1000 条消息 + 50 任务 SQLite WAL 写入与分页查询 | 通过 | 936 ms |
| `LiveAdapters_WrongPathReturnsNotInstalled_AndCodexDshProbeSafely` | 错误路径报缺失、Codex/DSH 真实无推理握手、豆包诚实不标 Connected | 通过 | 3 s |

## 2. 发布产物与校验（win-x64 self-contained single-file）

| 文件 | 大小 | SHA-256 |
|---|---|---|
| `release/Synapse.exe` | 164,059,503 bytes (~156.5 MB) | `5d1a4938335d506f0d4005e85d8e88a4ef3cc5d9a96915bb9057d1cb535ec8f3` |
| `release/Synapse.Bridge.exe` | 69,854,179 bytes (~66.6 MB) | `889edf9d3a46820f0b47766bba466c224662e584c46f0c2617d5bead3dc35152` |

> 注：两份 EXE 均为未签名本地构建（无商业代码签名证书），校验值同时写入 `release/SHA256SUMS.txt`。

## 3. 实机启动与截图验证

- `Synapse.Bridge.exe --help` 与 `status`：正常输出 JSON 快照，退出码 0。
- `Synapse.exe` 独立启动实测：
  - 冷启动出窗耗时：约 `1.98s`
  - 6 秒完成后台探测后常驻内存（WorkingSet）：约 `261.2 MB`（不含外部 harness 进程内存）
  - 自动创建 `%LOCALAPPDATA%\Synapse\state.sqlite`（WAL）
  - 实测截图已保存至 [`docs/synapse-overview.png`](synapse-overview.png)：正确显示 **已连接适配器 2**（Codex RPC + DSH ACP）、Codex 实时官方额度 **7%**（`codex/primary(300m) · 推导值`）、豆包 **无本地接口**、其余 4 项 **CLI未安装**。

## 4. 诚实标注的未完/受限项

- **真实模型推理 smoke**：因本次任务未获授权消耗真实付费额度，未发送任何真实 `turn/start` 或 `session/prompt` 请求；已完成协议握手与只读额度读取验证，全闭环由 Mock 演练与单元测试验证。
- **WorkBuddy / TRAE / Antigravity / OpenCode 独立 CLI**：本机尚未安装独立 CLI，已预置配置化 ACP/JSONL 模板与安装引导，未虚标为绿色可用。
- **豆包桌面端**：不存在已证实的官方本地主动 prompt 接口，已明确标注 `无本地接口`。
- **本机环境已知现象**：构建时出现 1 条非阻塞警告 `CS1668`（本机环境变量 `LIB` 指向不存在的 MSVC 目录），不影响 .NET 托管编译与运行。
