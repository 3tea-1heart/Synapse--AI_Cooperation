# Synapse · 协议、适配器与通信规范

## 1. 核心架构

- **Synapse.Core** (`net8.0`)：SQLite WAL 权威状态存储、乐观锁原子认领、路径安全校验、Git worktree / 隔离快照、策略与预算守卫、循环防护、确定性零 LLM 调度器、统一 `SynapseService`。
- **Synapse.Adapters** (`net8.0`)：`IHarnessAdapter` 合同与多协议实现：
  - `codex-rpc`：`codex.exe app-server --listen stdio://`（Codex wire 省略 `jsonrpc` 字段；动态扫描目录，不硬编码版本哈希目录）。
  - `dsh-acp` / `workbuddy-acp` / `trae-acp` / `antigravity-acp` / `opencode-acp`：通用 **ACP v1 stdio JSON-RPC 2.0**（`.cmd` 仅传固定字面量参数，prompt 经 JSON-RPC stdin 传输，绝不拼入 shell）。
  - `JsonlEventParser`：JSONL 后备解析与 WorkBuddy `usage_update` 按 `(session_id, request_id, stage)` 去重并忽略 `snapshot`。
  - `doubao-manual`：诚实报告桌面程序/进程存在与否，严禁将进程存在视为 idle/busy。
  - `mock`：进程内确定性模拟（`IsDemo=true`）。
- **Synapse.Bridge** (`net8.0`)：共享 `SynapseService` 的 stdio **MCP Server** (`2024-11-05`) 与 CLI 客户端，不向 AI 暴露 SQLite 文件路径。
- **Synapse.Desktop** (`net8.0-windows` WPF)：中文暗色研究院工作台。

## 2. 标准任务状态机

```text
Draft → Ready → Queued → Claimed → Running
                           ↕ WaitingInput / WaitingBudget / Blocked
Running → Submitted → Reviewing → Accepted
                      ↘ ChangesRequested → Queued / Ready
Accepted → MergePending → Merged → Published
其他: Cancelled / Failed / InterruptedUnknown / Superseded
```

- `Failed` 严禁直接跳转 `Accepted`；
- `Merged` 与 `Published` 严格分离；
- 重启时处于 `Running` / `Claimed` 的任务强制标记 `InterruptedUnknown`，禁止自动重发 prompt。

## 3. MCP 工具列表（最小暴露）

所有调用强制通过 `AgentToken` 校验，**`senderId` 始终源自已认证令牌**，禁止模型伪造；严格限定授权项目，跨项目请求直接拒绝。

| 工具名 | 用途 |
|---|---|
| `list_projects` / `project_snapshot` | 仅返回授权项目摘要 |
| `list_tasks` / `get_task` / `claim_task` | 查询任务 / 按 `expectedVersion` 原子认领 |
| `post_message` / `send_direct` / `read_inbox` / `ack_message` | 项目频道（`#discussion`/`#decisions`/`#handoff`/`#review`）、私信、游标已读 |
| `propose_task` / `request_help` | 写入提案队列（不得绕过调度器直接派单） |
| `report_progress` / `report_blocker` | 汇报阶段证据 / 生成待人类决策的阻塞项 |
| `submit_artifact` / `request_review` / `submit_review` | 登记 SHA-256 产物 / 请求与提交独立审查（禁止自审） |
| `quota_snapshot` / `get_context` | 只读非敏感额度快照 / 项目本地知识摘要 |
