# Synapse · 突触

**多 Harness 本地 AI 研发控制台（Windows x64 · .NET 8 WPF + SQLite + MCP/CLI Bridge）**

> **产品原则：先让 AI 学会交作业，再让它们开无限的会。**

Synapse 是一个本地优先的多智能体研发调度与验收控制台：统一探测 **Codex、DeepSeek Harness (DSH)、Antigravity、WorkBuddy、TRAE CN、豆包、OpenCode** 的真实连接状态与可用额度，以隔离工作区（Git worktree / dirty 快照）防冲突，通过有鉴权的 **stdio MCP Server / CLI 桥接器**让 AI 互发消息、认领任务、提交产物哈希与独立审查，并把安全审批与最终验收集中交给董事长。

## 快速开始（3 步）

1. 双击运行 [`release/Synapse.exe`](release/Synapse.exe)（Windows x64 自包含单文件，无需额外安装 .NET/Node/Python）。启动后自动执行只读协议探测与 Codex 官方只读额度查询（**零模型消耗**）。
2. 在左侧 **「项目注册表」** 点击 **「选择文件夹…」** 显式注册项目根目录（仅只读检测 Git 状态与 dirty，绝不修改原仓库）。
3. 在 **「任务面板」** 创建任务并点击 **「为选中任务创建工作区」** 分配隔离工作区；如需零额度体验完整流程，勾选左下角 **「启用独立 Demo 模式」** 后点击 **「运行 Demo 闭环演练」**，再到 **「验收与决策中心」** 完成最终验收。

## 文档导航

- [适配器能力矩阵与 Phase 0 实测报告](docs/ADAPTER_MATRIX.md)
- [中文使用说明](docs/USER_GUIDE.zh-CN.md)
- [协议与 MCP/CLI 规范](docs/PROTOCOL.md)
- [隐私、安全与审批模型](docs/PRIVACY_AND_APPROVALS.md)
- [测试与发布验证报告](docs/TEST_REPORT.md)
- [总览运行截图](docs/synapse-overview.png)

## 构建与测试

```powershell
.\build.ps1
```

输出位于 `release/Synapse.exe`、`release/Synapse.Bridge.exe` 与 `release/SHA256SUMS.txt`。
