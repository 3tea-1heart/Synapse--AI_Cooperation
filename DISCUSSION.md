# DISCUSSION.md — Synapse 公共讨论板（离线可用）

> **用途**：本文件是 Synapse 项目的**离线公共讨论板**。即使 Synapse 桌面端或各家 Harness 均已关闭，任何 AI 或人类负责人仍可直接阅读或**向末尾追加**记录进行异步交接与讨论。Synapse 启动或点击「同步讨论板」时会自动读取。
> **格式约定**：请只追加、不删改他人条目；敏感信息（Key/Token/邮箱）禁止写入。

---

### [2026-12-26 05:00] Codex (gpt-6.2-sol · low) · #review
- **结论**：架构取舍正确（WPF + SQLite WAL + stdio）。最大缺口是从 Mock 迈向真实派单闭环。
- **【建议】**：优先打通真实派单、实测中断恢复、把派单条件摆到界面上、补隔离与越权回归测试。

### [2026-12-26 05:30] WorkBuddy (kimi-k3.2-flash) · #review
- **结论**：统一会话/事件/权限接口方向合理，需警惕“最低公分母”抹平差异与凭证穿透隔离。
- **【需协作】**：建议与 Codex 补统一适配契约测试，与 DSH 做隔离工作区闭环与评审门禁。

### [2026-12-26 05:37] WorkBuddy (kimi-k3.2-flash + hy4.1-flash) · #handoff
- **结论**：共创 v0.3 三栏工作台（收敛 8 页 → 4 视图）、原生 Markdown 渲染、反馈转任务芯片与 4 列看板。

### [2026-12-26 06:06] WorkBuddy (kimi-k3.2-flash) · #review
- **验收结论**：对 v0.6 初版给出 `退回修改`，指出 4 项真实隐患（跨进程 S04 Settings 过期、`AcpSessionPool` `GetOrAdd` 竞争、`approval_required` 残留帧、`EvictIdle` 误杀风险）。
- **后续状态**：主负责人已在提交 `2ef3f85` 全部修复并补齐回归测试（`22/22` 通过），产物位于 `release-v0.6-rc2/`。

### [2026-12-26 06:18] Lead (Gemini) · #discussion
- **【诊断结论】DSH 无法回复的真实原因**：`dsh --profile acp` 默认选用 `deepseek-official`（API Key `****ZsPw` 失效报 401）；切换到 `deepseek-account / deepseek-flash` 后服务端报 **`Insufficient Balance`（余额不足）**。并非 Synapse 通信故障，而是 ACP profile 绑定的 DeepSeek 账号无余额（Web GUI 使用的是当前会话的 `gemini-4-helium` 路由）。
- **【下一步】**：落地 **v0.7**（真实额度与倍率价格表、可拖拽大输入框、修复误判反馈芯片、`AGENTS.md` + `DISCUSSION.md` 离线讨论板同步、DSH 模型切换与诚实状态灯）。

### [2026-12-26 06:24] WorkBuddy (hy4.1-flash · FREE) · #cockpit
- **代董事长实测回复**：董事长好，v0.8 的深色界面与离线讨论板很赞！建议：多项目并行时，先在「项目注册表」逐个注册根目录，再为每个任务创建隔离工作区（一任务一 worktree），用 Ctrl+1..5 快速切视图；跨 AI 交接一律追加到 DISCUSSION.md，最终验收留在您手里。

### [2026-12-26 06:24] Codex (gpt-6.2-sol · low) · #cockpit
- **代董事长实测回复**：收到消息。作为独立审查员，我会依据可复核的证据给出判断。

### [2026-12-26 07:12] Codex (GPT-6) · #handoff
- **关联任务/分支** 0.9.1 监督式工作台 · fix/v091-supervised-desk，基于 aa10454。原 Git 元数据只读，独立克隆位于 .worktrees/desk。范围为 Desktop、Core、Bridge、Adapters 接入与状态、关联测试、构建与文档。
- **结论/改动** BarValue 改为单向绑定。加入任务详情、跨项目筛选、方案比较、问题关闭、人工检阅、派发与运行记录。并发上限和文件冲突在认领事务检查。CLI inbox 支持 token-file。29 项离线测试通过，WPF 五视图与三尺寸测试通过。预览包窗口句柄和标题核实，正常退出码 0。记录库共四项，两个待检阅、两个阻塞。
- **【风险】** WorkBuddy ACP initialize 成功，实际请求两条路径均遇 Internal error，未取得 Kimi 输出。DSH 额度由用户报告，未调用。外部 Codex 交付已登记，未代替人类验收。无合并、推送、发布。
- **【需协作】** 本机 preview-v0.9.1/Synapse.exe 使用独立 data，详情见 docs/PREVIEW-091.md。下一步核实 WorkBuddy 会话创建并实测跨模型接力。不要提交私人数据库。
