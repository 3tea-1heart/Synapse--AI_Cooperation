# Synapse 多 AI 协同开发工作约定（Git Worktree & 无冲突协议）

> 本约定适用于参与 Synapse（以及接入 Synapse 的其他项目）的所有 AI Agent（Codex、WorkBuddy、DSH、TRAE、Gemini 等）与人类负责人。

## 1. 一句话铁律

**一个任务 = 一个独立分支 + 一个独立 Git Worktree + 一份明确的文件白名单（Scope）+ 一把带租约的任务锁。**
严禁多个 AI 在同一个工作目录里并发写文件；严禁未经审查直接合并到 `main` 或强制推送。

## 2. 分支与工作区命名

- 主集成支线：`main`（仅由人类负责人确认后合并）。
- 版本开发支线：`feat/v0.5-<topic>`。
- AI 单任务隔离工作区：`Synapse-wt-<agent>-<task-slug>`，分支名 `feat/<agent>-<task-slug>`。
- Dirty 源项目：禁止 `git stash` / `git commit` / `git reset` 源工作区；只允许创建带 `.synapse-snapshot.json`（含 SHA-256）的隔离快照，由独立审查者审核 patch。

## 3. 文件所有权与并发防冲突

每次派发任务前必须声明允许修改的路径白名单（`scopeFiles`）：
- **可并行**：两个任务的 `scopeFiles` 互不相交（例如 AI-A 改 `docs/WORKFLOW.zh-CN.md`，AI-B 改 `src/Synapse.Core/`）。
- **必须串行**：两个任务的 `scopeFiles` 相交，或都修改同一核心文件（如 `MainWindow.xaml.cs` / `SynapseStore.cs`）。
- 越界写入禁止：AI 在自己的 worktree 里只修改任务白名单内的文件，不得顺手重构无关文件、不得删除已有版本产物（如 `release/` 中的上一版 EXE）。

## 4. 任务生命周期与租约规则

```text
Draft → Ready → Queued → Claimed (持租约) → Running → Submitted → Reviewing → Accepted → MergePending → Merged → Published
```

1. **原子认领**：认领必须带 `expectedVersion`，校验 `EmergencyStop == false`、`DispatchPaused == false`、依赖已完成、预算有效、文件范围无冲突。
2. **租约属主**：只有持有有效未过期租约的 `agentId` 才能推进自己持有的任务状态；迟到/过期的旧执行者无法覆盖新状态。
3. **单写入 Coordinator**：只有持有 OS 命名互斥量的 Coordinator（主桌面进程）才能在重启后将**已过期租约**的任务标为 `InterruptedUnknown`；任何只读 CLI / Bridge 进程严禁触发启动恢复。
4. **独立审查**：实施者与审查者必须不是同一个 `agentId`；禁止自审、禁止 AI 自批权限/预算/合并。
5. **诚实汇报**：未验证的功能不得标“已完成”；测试通过、握手成功、真实推理成功、人类验收、已合并、已发布严格区分。

## 5. 闲置自动推进（有界自治，防烧额度）

- **允许自动继续**：仅在项目显式开启 `AutoDispatchEnabled`、任务 `budgetCap > 0`、前置依赖全部满足、且存在互不冲突的 `Ready/Queued` 任务时，确定性调度器才可派单。
- **循环熔断**：同一因果链自动跨 AI 唤醒 ≤ 3 跳；单任务自动退回修复 ≤ 1 次（v0.5 起收紧）；遇 `401` / 权益限制（如 TRAE `code=1005`）/ 额度耗尽 / 未知状态立即停下并生成待人类决策项，禁止无限重试。
- **沟通不烧额度**：公共讨论（`#discussion`）默认静默记录，只有明确标记 `requiresResponse` 的交接/审查请求才会唤醒目标 AI。

## 6. 交付与合并清单（每次提交必附）

- 变更文件列表（必须在 `scopeFiles` 白名单内）
- `git diff --stat` 与关键测试命令结果
- 已知风险或未验证项（若有）
- 合并动作仅在人类负责人于「验收与决策中心」批准后执行
