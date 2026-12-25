# Synapse · 突触 — 中文使用说明

## 1. 3 步快速上手

1. **启动控制台**：双击 `release\Synapse.exe`。软件无管理员权限运行，不改 `PATH` / 防火墙 / 开机启动；数据默认保存在 `%LOCALAPPDATA%\Synapse\`。启动时自动对本机 Harness 进行只读握手探测（不发起任何模型推理、不消耗额度）。
2. **注册项目与连接 AI**：
   - 切到 **「项目注册表」**，用文件夹选择器显式选中项目根目录并点击 **「注册项目」**。Synapse 只会执行只读 `git status` / `rev-parse` / `worktree list`；若仓库存在未提交修改（dirty），任务工作区会自动降级为**隔离快照副本**，绝不 `stash` / `commit` / `reset` 原仓库。
   - **Codex** 与 **DSH** 在本机已自动发现并握手成功；**Antigravity / WorkBuddy / TRAE / OpenCode** 安装对应官方独立 CLI 后点击顶部 **「探测适配器 & 刷新额度」** 即可启用；**豆包桌面版** 无官方本地主动接口，保持诚实的「无本地接口」状态。
3. **分派任务与验收**：
   - 在 **「任务面板」** 填写标题、目标、文件范围（逗号分隔，防并发冲突）与预算上限（未填预算禁止自动派单）。
   - 点击 **「为选中任务创建工作区」** 为任务生成独立 Git worktree 或快照副本。
   - 勾选左下角 **「启用独立 Demo 模式」** 可零额度演练：`认领 → 隔离工作区 → Mock 执行 → 产物 SHA-256 → 独立审查 → 验收与决策中心`。Demo 数据与真实账号/额度严格隔离，取消勾选即清理。

## 2. 顶部全局安全控件

- **探测适配器 & 刷新额度**：仅执行无推理协议握手与 Codex 官方 `account/rateLimits/read` 只读读取。
- **暂停派单**：暂停后续新任务派单，不影响已有运行。
- **急停**：立即激活全局急停，禁止新启动、新认领与跨 AI 自动唤醒。

## 3. 无 GUI / MCP 接入（`Synapse.Bridge.exe`）

对于支持 MCP 的 harness，可使用随附的 `release\Synapse.Bridge.exe` 以 stdio 模式接入：

```powershell
.\release\Synapse.Bridge.exe mcp --token <scoped_token> --data-root "$env:LOCALAPPDATA\Synapse"
```

也可通过 CLI 查看状态或收发频道消息：

```powershell
.\release\Synapse.Bridge.exe status
.\release\Synapse.Bridge.exe post --token <scoped_token> --project <projectId> --channel discussion --text "进度已更新"
.\release\Synapse.Bridge.exe inbox --token <scoped_token> --project <projectId>
```

> **说明**：`Synapse.exe` 与 `Synapse.Bridge.exe` 尚未进行代码签名证书签名；若 Windows SmartScreen 弹出未签名提示，请核对 `release\SHA256SUMS.txt` 中的哈希值一致后再决定运行。本工具仅在本地交付，不上传任何代码或数据。
