# Synapse v0.5 · 独立验收缺陷修复与测试报告

- 审阅基线：`Synapse-v0.5-产品验收与Gemini开发任务书.md`（咬咬花审阅，基于 v0.4 `854b6f4`）
- 开发分支：`feat/v0.5-trusted-console`（保留 `release/` v0.4 原产物未覆盖，新候选产物输出至 `release-v0.5/`）
- 验证日期：2026-12-26（Asia/Shanghai）

## 1. P0 五项已实测缺陷（S01–S05）修复与回归验证

| ID | 原缺陷 | 修复方案 | 独立回归测试 | 状态 |
|---|---|---|---|---|
| **S01** 严重 | 任意新建 `SynapseService`（含 `Bridge status`）都会把运行中任务标为 `InterruptedUnknown` | `SynapseService` 新增 `isCoordinatorOwner = false` 默认值；仅持有每 `data-root` 唯一 **OS Named Mutex** 的 Coordinator 才执行恢复，且默认仅恢复**租约已过期或为空**的任务；`Bridge` 强制 `isCoordinatorOwner: false` | `S01_SecondaryBridgeService_DoesNotInterruptActiveLeasedTask`、`CrashRecovery_MarksRunningTasksAsInterruptedUnknown` | **已修复并通过** |
| **S02** 严重 | `McpServer.claim_task` 未先校验任务所属项目，可跨项目认领 | 新增 `EnsureTaskInProject(token, taskId)` 并在 `claim_task` 及全部 task/artifact/review/reply 入口强制校验，不泄露其他项目任务是否存在 | `S02_S03_McpCrossProjectClaim_ReadOnlyScope_AndRevocation` | **已修复并通过** |
| **S03** 严重 | Token `scopes` 只存不验，且仅在构造时认证一次 | 新增 `SynapseService.AuthorizeToken`/`HasScope` 细粒度能力校验（`read`, `message:write`, `task:claim`, `progress:write`, `artifact:submit`, `review:submit`），**每次 `tools/call` 重新查库校验撤销/过期/项目/权限**；新增 `SynapseStore.RevokeToken` | `S02_S03_McpCrossProjectClaim_ReadOnlyScope_AndRevocation` | **已修复并通过** |
| **S04** 高 | `ClaimTask` 未检暂停/预算/依赖；GUI 未用隔离工作区且急停不取消活跃运行 | `ClaimTask` 强制校验急停、暂停、预算守卫与前置依赖；GUI 引入 `ConcurrentDictionary` `RunRegistry`，急停立即向所有活跃 run 发取消信号；派单禁用 `Environment.CurrentDirectory` 回退，写入模式强制关联任务并分配隔离工作区 | `S04_ClaimTask_EnforcesPause_Budget_AndDependencies` | **已修复并通过** |
| **S05** 高 | 首页/动态用 `ASC LIMIT`，超过 80/150 条后停在旧页 | `SynapseStore` 新增 SQL 层过滤的 `ListRecentMessages(projectId, channels, agentFilter, beforeSeq, limit)`（`ORDER BY seq DESC LIMIT` 后按正序返回）；定时刷新在活跃 run 期间也继续更新动态与待办 | `S05_ListRecentMessages_ReturnsNewest40Of151MixedChannels` | **已修复并通过** |

## 2. 顺带修复的 P1 缺陷

- **P1.1 错误项目转发**：切项目/重载聊天时清空 `_lastAiReplyText` / `_lastAiSender` / `_lastAiProjectId`，转发/建任务/存决策全部校验 `_lastAiProjectId == _selectedProjectId`。
- **P1.2 模型异步选择竞态**：`SelectAdapterAsync` 引入 `_selectionGeneration` 序号守卫，防止快速切换 AI 时旧异步结果回写错模型。
- **P1.4 任务不再“消失”**：`任务看板` 新增独立 **「异常 / 中断 / 已归档」** 条带，显式展示 `Failed`、`Cancelled`、`Superseded`、`InterruptedUnknown` 并提供 **「重新入队」**。
- **版本一致与隔离测试启动**：全部 `.csproj`、`McpServer.serverInfo`、`Bridge --help` 与桌面顶栏统一为 **`v0.5.0`**；`Synapse.Desktop` 新增 **`--data-root <dir>`** 参数支持隔离测试。

## 3. 自动化测试与发布产物校验

- **xUnit 测试**：`tests/Synapse.Tests` **17 / 17 全部通过**（`Release`, 14 s）。
- **隔离实机启动验证**（`--data-root <temp>`，未接触生产数据库）：
  - `Synapse.Bridge.exe --help` 与 `status`：显示 `v0.5.0`，退出码 0，项目/任务/审批均 0。
  - `Synapse.exe --data-root <temp>`：冷启动出窗 **`1.805 s`**（≤ 3 s 目标），5 秒后常驻内存 **`285.1 MB`**，自动创建隔离 `state.sqlite`。
  - 生产数据库校验：`projects: 1, tasks: 3, pendingDecisions: 0`（未被 Bridge 或测试改动）。

| 版本 / 目录 | 文件 | 大小 | SHA-256 |
|---|---|---|---|
| **v0.4（保留未覆盖）** `release/` | `Synapse.exe` | 164,123,503 B | `db0144f32f89584f07ef4e97f9452c38b8b8ab67768f1c7022f8aee138f1cb31` |
| **v0.4（保留未覆盖）** `release/` | `Synapse.Bridge.exe` | 69,885,411 B | `403d2daa4dbd7f10599c0e7482ac90de902489516d5433de9d6bb05f96e709e5` |
| **v0.5（本轮候选）** `release-v0.5/` | `Synapse.exe` | 164,132,719 B | `831bea5188857cddf4ac1b7fabea9c4c8a75b92ba63e252e43ac8cc37859e9a2` |
| **v0.5（本轮候选）** `release-v0.5/` | `Synapse.Bridge.exe` | 69,890,531 B | `b973f8d64c99abffa8d425ba6841a010daec00f389bad1159f33bf3e476c8884` |

## 4. 诚实标注：真实协作试运行与剩余待办（v0.6）

- **WorkBuddy 隔离 worktree 实改尝试**：本轮真实创建了 `Synapse-wt-wb-docs`（分支 `feat/wb-workflow-doc`）并派发创建 `docs/WORKFLOW.zh-CN.md` 的任务给 `kimi-k3.2-flash` / `hy4.1-flash`；两者均返回 `401 Authentication required`（`cli-external-link` 短期 Bearer token 已过期），未修改任何文件。已安全清理空 worktree，并由主负责人补写该文档，**不虚报为 WorkBuddy 已完成提交**。
- **待 v0.6 继续推进**：
  1. 会话级自动注入 scoped `Synapse.Bridge mcpServers`（目前 MCP 已通过完整测试，但 ACP `session/new` 默认仍传空 `mcpServers`）；
  2. ACP `session/request_permission` 交互式暂停→人类审批→恢复闭环；
  3. 多分辨率/DPI（1280×720 / 1366×768 / 1920×1080）自动巡检与窄屏折叠布局；
  4. 目标 → 多任务 DAG 自动编排与双模拟 Agent 并行长跑压测。
