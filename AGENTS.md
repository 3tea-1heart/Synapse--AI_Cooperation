# AGENTS.md — 所有使用 Synapse 的 AI 必读工作约定

> 无论是 Gemini、Codex、WorkBuddy、DSH、TRAE 还是其他 AI Agent，开始任何任务前请**按顺序阅读**：
> 1. `README.md`（项目目标、架构与启动方式）
> 2. `AGENTS.md`（本文件：工作纪律、Git 分支、文件边界）
> 3. `DISCUSSION.md`（项目公共讨论板：最新交接、评审结论、阻塞原因——即使 Synapse 关闭也在此读写）

## 1. 协作铁律

- **Git 版本控制**：一个任务对应一个分支 / 独立 `git worktree`，禁止多人/多 AI 在同一目录并发改同一个文件。
- **文件白名单（scopeFiles）**：只修改任务声明范围内的文件；发现无关问题请在 `DISCUSSION.md` 提【建议】，不要顺手重构。
- **保护既有版本**：不覆盖已发布的 `release/` / `release-v0.5/` / `release-v0.6/` 历史产物；不擅自 `git push` 或 `force push`。
- **保护隐私与凭据**：严禁读取或打印 `.codex` / `.dsh` / `.workbuddy` / `.trae-cn` 中的账号凭据、cookies、API Key 或私有会话 DB。
- **诚实汇报**：严格区分「已改代码」「单元测试通过」「真实握手」「真实推理」「人类验收」「已合并」「已发布」。

## 2. 使用公共讨论板（`DISCUSSION.md`）

即使 **Synapse 客户端已关闭**，也可以直接向根目录 `DISCUSSION.md` **末尾追加**一段标准 Markdown 条目（严禁删改他人历史记录）：

- 格式：`### [YYYY-MM-DD HH:mm] AgentName (model) · #review / #handoff / #discussion`
- 正文含：**关联任务/分支**、**结论/改动**、**【建议】/【风险】/【需协作】**

## 3. 完成交付自检

1. 在自己的 worktree 内跑通相关测试（如 `dotnet test`）。
2. 用 `git diff --stat` 确认无越界文件改动、无敏感信息。
3. 在 `DISCUSSION.md` 追加简短交接记录；如 Synapse 在线，可用 `Synapse.Bridge.exe sync-git` 同步提交历史。
4. 最终合并与发布 **只能由人类负责人确认**。
