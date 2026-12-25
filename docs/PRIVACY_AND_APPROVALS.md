# Synapse · 隐私、安全与审批模型

## 1. 本地优先与零私密抓取

- 无云端账号、无遥测、无自动对外上传代码/数据库/日志。
- **严禁**读取 `.codex` / `.dsh` / `WorkBuddy` / `TRAE` / `豆包` 的 cookies、登录数据库、API key、私有 session DB 或抓包逆向私有 IPC。
- 日志、事件流、消息总线均经 `PathSecurity.RedactSecrets` 自动脱敏（`Bearer`、`api_key`/`token`/`secret`/`password`、`sk-*`、邮箱、`userId`）。
- 数据默认存放 `%LOCALAPPDATA%\Synapse\state.sqlite`（WAL 模式 + 事务 + 参数化查询），不向 AI 暴露原始数据库路径。

## 2. 路径安全与工作区隔离

- `PathSecurity.NormalizeAndValidateUnderRoot` 强制拦截：
  - 相对路径越界（`..`）
  - UNC 路径（`\\server\share`）与设备路径（`\\.\`、`\\?\`）
  - 控制字符（`\0`、`\r`、`\n`）
  - 符号链接 / Junction 逃逸出授权根目录
- 源项目仅只读探测；干净 Git 仓库使用独立 `git worktree`；**dirty 仓库与非 Git 项目创建隔离快照并生成 `.synapse-snapshot.json`（含文件 SHA-256）**，绝不 `stash`、`commit` 或 `reset` 源项目。

## 3. 防无限循环与人类决策权

- **预算守卫**：`budgetCap` 为空或 ≤ 0、手动额度过期、额度耗尽时自动阻断派单。
- **循环防护**：跨 AI 自动唤醒默认上限 `3` 跳；自动退回修改默认上限 `2` 次；相同 `(project, recipient, task, contentHash)` 自动去重。
- **不可信输入**：聊天内容仅为数据，检测到疑似提示注入（如“忽略以上权限”“强制推送”）会标记 `untrusted-flagged`，绝不触发授权。
- **禁止自审与自批**：实施 Agent 不能对自己的任务执行 `submit_review`；`TaskAcceptance`、`MergeApproval`、`Permission`、`BlockerResolution` 只能由人类在 **「验收与决策中心」** 处理。
