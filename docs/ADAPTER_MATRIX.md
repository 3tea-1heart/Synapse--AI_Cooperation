# Synapse · Harness 适配器能力矩阵与 Phase 0 实测报告

- 探测时间：2026-12-26（Asia/Shanghai）
- 运行环境：Windows x64，`Git 2.48.1.windows.1`、`Node v24.14.1`、`npm 11.11.0`、`uv 0.10.9`、`.NET SDK 8.0.419`、`Python 3.11`（`PATH` 可用）
- 探测原则：**零模型推理、零账号密钥读取、零配置修改、不读取私有 session DB**；仅执行只读路径发现、`--version`/`--help`、JSON Schema 生成与最小 `initialize` / 只读额度握手。
- 脱敏说明：所有用户邮箱、userId、accountId 均已脱敏，不写入仓库、日志或文档。

## 1. 本机实测总表

| Harness | 探测路径 / 版本 | 本机状态 | 推荐标准协议 | 实测证据等级 | 额度读取能力 | 缺口与说明 |
|---|---|---|---|---|---|---|
| **Codex** | `C:\Users\VICTUS\AppData\Local\OpenAI\Codex\bin\d4f3af0af09861c7\codex.exe` (`codex-cli 0.180.0-alpha.5.1`) | 运行中 / **可连接** | `app-server --listen stdio://`（优先）；`exec --json`（后备） | **已实测握手 + 已实测只读额度接口** | **Official API (`account/rateLimits/read`)** | 已生成 335 份官方 JSON Schema。实测返回 `chatgpt / plus`（脱敏）、`ordinaryUsageAllowed=true`、primary 300 分钟窗口与 secondary 10080 分钟窗口 `usedPercent` 与 `resetsAt`、credits 余额。**禁止硬编码哈希版本目录**；Synapse 通过目录扫描动态定位最新 `codex.exe`。真实任务推理需用户显式授权预算。 |
| **DSH (DeepSeek Harness)** | `E:\deepseek\resources\runtime\cli\bin\dsh.cmd` (`0.3.0-rc.5`) | **ACP 可连接 / 默认 API Key 失效 (`401`)** | ACP v1 stdio：`dsh --profile acp`（优先）；`dsh --profile headless --json --session-id`（后备） | **已实测 `initialize` + `session/new` 成功**；实际 `session/prompt` 返回 `Authentication Fails, Your api key: ****ZsPw is invalid`（但 `llm-deepseek-account` 加载了 2 个模型） | **未知 / 无公开余额接口** | 协议层完全连通；需要在 DSH 自身设置中修正或切换默认 provider（将失效的 API Key 切回有效账户），Synapse 不读取也不修改 DSH 凭据。 |
| **Antigravity** | `C:\Users\VICTUS\AppData\Local\Programs\Antigravity\Antigravity.exe` (`2.43.1.0`) | 桌面客户端已安装 / **独立 CLI 缺失** | 官方 `agy acp` / `agy -p --output-format stream-json` | **仅桌面可执行探测**（`resources\bin` 下仅发现 `agy-desktop-helper.exe`、`agy-desktop-rtc.exe`） | 未知 | 桌面版存在，但 PATH 与默认目录均未发现独立 `agy` CLI。Synapse 已预置配置化 ACP/JSONL 适配器模板；用户安装官方 `agy` CLI 并登录后即可在“设置与诊断”重探启用。 |
| **WorkBuddy** | `C:\Users\VICTUS\AppData\Roaming\npm\codebuddy.cmd` (`@tencent-ai/codebuddy-code 2.192.0`) | **已登录 / 可连接** | 官方 ACP v1 stdio：`codebuddy --acp --model <model>`；`stream-json` 后备 | **已实测完整真实推理闭环（ACP v1 + `stream-json`）**，模型 **`kimi-k3.2-flash`**（5.1s 完成真实评审；另有免费 **`hy4.1-flash`** x0.00 credits 等 20 个模型） | 观察消耗（`usage_update` 去重），无公开余额 API | Synapse 默认预设 **`kimi-k3.2-flash`** 并过滤 `agent_thought_chunk` 私有思维链，仅流式展示公开输出 `agent_message_chunk`。 |
| **TRAE CN** | `C:\Users\VICTUS\AppData\Local\Programs\TraeCLI\bin\traecli.cmd` (`traecli 0.226.0`) | **已登录·服务端权益限制 (`code=1005`)** | 官方 ACP v1 stdio：`traecli acp serve`（`session/set_config_option` 切模型） | **已实测登录成功 + `session/new` 28 个真实模型 + 选中 `DeepSeek-V4.1-Flash-1214`**；实际推理被服务端拒绝：`会员可使用 CLI 功能，请升级权益` | 未知 | 账号登录已保存，但当前账号非会员，TRAE 服务端拒绝 CLI 执行（`code=1005`）。Synapse 如实透传该阻断提示，绝不绕过厂商权益限制；如升级权益或改用 TRAE IDE MCP 模式即可继续协作。 |
| **豆包 (Doubao)** | `E:\doubao\app\Doubao.exe` (`147.0.7727.149`) | 运行中 / **不支持主动本地 API** | Manual / MCP-only；或用户另行授权火山方舟 HTTP API | **仅进程与 DLL 探测**（存在 `mcp_helper.dll`，非本地 prompt API） | 未知（桌面权益与方舟 API 计费分离） | 消费级桌面端无已证实的本地程序化发送任务接口。**严禁**将 DLL 存在误标为可调用接口，严禁抓包、读 cookies 或逆向私有 IPC。Synapse 如实显示“桌面客户端运行中 / 主动控制未接入（状态未知）”。 |
| **OpenCode** | 未安装 | **未安装** | 官方 `opencode acp` / `opencode run` | 未探测到可执行文件 | 取决于配置的 provider | Synapse 已预置配置化 ACP / JSONL 模板，用户安装后指定路径即可重探。 |
| **MockAdapter (内置)** | 进程内合成适配器 | **仅用于测试与演示模式** | 内存事件总线（确定性 fixture） | 已实现并通过自动化测试 | 合成（带醒目 `[DEMO]` 标签） | 严格与真实适配器隔离；真实统计中永不混入 Mock 账户或额度。 |

## 2. 协议握手摘要（脱敏原始证据）

### 2.1 Codex `app-server --listen stdio://`
- 协议特点：stdio JSONL，Codex wire 可省略 `"jsonrpc":"2.0"` 字段。
- 请求：`{"id":1,"method":"initialize","params":{"clientInfo":{"name":"synapse-probe","title":"Synapse Probe","version":"0.1.0"},"capabilities":{"experimentalApi":true}}}`
- 响应关键字段：`userAgent: "synapse-probe/0.180.0-alpha.5.1 (Windows 10.0.22621; x86_64)..."`, `platformOs: "windows"`
- 后续通知：`initialized` -> 调用 `account/read` 与 `account/rateLimits/read`
- `account/rateLimits/read` 关键字段（时间与数值为实测快照，敏感 ID 已移除）：
  - `ordinaryUsageAllowed`: `true`
  - `rateLimits.limitId`: `"codex"`
  - `rateLimits.planType`: `"plus"`
  - `rateLimits.primary`: `{ usedPercent: 93, windowDurationMins: 300, resetsAt: <unix_ts> }`（剩余 7% 为推导值）
  - `rateLimits.secondary`: `{ usedPercent: 71, windowDurationMins: 10080, resetsAt: <unix_ts> }`（剩余 29% 为推导值）
  - `rateLimits.credits`: `{ hasCredits: false, unlimited: false, balance: "0" }`
- 关键任务控制方法（来自本版生成 Schema）：`thread/start`, `turn/start` (`required: ["input","threadId"]`), `turn/interrupt` (`required: ["threadId","turnId"]`), `turn/steer`。

### 2.2 DSH `--profile acp`
- 协议特点：标准 ACP v1 stdio JSON-RPC 2.0。
- 请求：`{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{"fs":{"readTextFile":false,"writeTextFile":false},"terminal":false},"clientInfo":{"name":"synapse-probe","title":"Synapse Probe","version":"0.1.0"}}}`
- 响应：`{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"deepseek-harness-acp","version":"0.0.1"},"agentCapabilities":{"mcpCapabilities":{"http":true},"promptCapabilities":{"image":false,"audio":false,"embeddedContext":false},"sessionCapabilities":{"close":{},"list":{},"resume":{}}},"authMethods":[]}}`

### 2.3 安全与边界确认
- 未触碰 `Afterimage`、`Sleeve_Garden`、`数学` 等其他用户项目。
- 注：路径 `E:\Users\VICTUS\Documents\ChatGPT\图像处理网站（Afterimage）` 按字面检测为不存在（可能目录名有差异），Synapse 不主动扫描父目录，由用户通过文件夹选择器显式注册。
- 未读取 `.codex` / `.dsh` / `WorkBuddy` / `TRAE` 的账号文件、cookies 或历史会话数据库。
- 未执行任何真实模型推理。
