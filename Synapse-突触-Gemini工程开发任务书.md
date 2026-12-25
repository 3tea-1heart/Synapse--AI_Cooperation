# Synapse · 突触｜多 Harness 本地 AI 研发控制台
## 给 Gemini / Antigravity 的正式开发任务书（Windows EXE）
2026-12-26 · 版本 0.1 设计与工程验收合同

> 你是本项目的架构师、桌面软件工程师和测试负责人。请在我的 Windows 电脑上实际建设 Synapse，而不是只写设计方案。优先完成可使用、可验证的最小闭环，最终交付可双击运行的 Windows x64 EXE、源码、安装/使用说明、测试与适配器实测报告。能够支持的真实功能务必实现；不能调用的 harness 明确标注降级/未接入，不要用模拟数据伪装已联网或已自动化。不要等待我批准日常可逆开发步骤，但不得擅自安装另一个付费服务、改变账号/安全权限、使用第三方密钥、覆盖正在开发的项目或公开推送。

# 1. 为什么做这个产品

我使用 Codex、WorkBuddy、TRAE、豆包、DeepSeek Harness（DSH）、Google Antigravity，并希望支持 OpenCode 和未来其他主流 harness。每个 AI 有自己的模型、账号、额度、工作区、会话和运行方式。目前依赖我在不同窗口中复制提示词、收集反馈、重复介绍项目、判断输出是否真实。这很浪费注意力，也造成并发代码冲突。

目标是一款**本地优先多智能体研发控制台**，不是一个聚合聊天网站。希望能同时看到不同 AI 的在线/忙碌/等待审批状态、剩余额度（有真实接口时）、正在推进的任务、进展、成果和阻碍；从一个界面给 AI 发任务，不需要每次打开原 harness 或手输提示词；不同 AI 能够给对方发送消息、请求帮助、提议任务、在项目公共讨论区写和读消息。每个项目有独立的统一根目录及各自任务工作区。AI 负责执行、沟通、检查并提出分派建议，ChatGPT 或我指定的模型当总指挥，我只负责少量决策与最终验收。

项目起源：我的 [ChatGPT 工作流讨论](https://chatgpt.com/c/6b2e82f9-8394-83ec-bd1e-bf8f66165db2?messageId=be4cbada-384b-44f9-9631-8106d79f0ced)。以下内容已足够实施，不要求 Gemini 能读取那个私人链接。

试点为 Afterimage 余像；随后再支持 Sleeve Garden、Ear Garden、数学知识库等。绝不把“有 65 项自动测试通过”“AI 自称完成”与“独立验收成功”“已合并”“已发布”混为一谈。平台要让董事长可以暂时离开，而不靠 AI 无限循环烧额度。

# 2. 已完成的本机调查（Gemini 先复核，不从零猜测）

以下为 2026-12-26 本机只读检查及公开文档；未进行实际模型推理、未读取账号密钥、未新装任何 CLI，未修改配置。PATH 中没有独立 codex、codebuddy、workbuddy、trae、traecli、doubao、dsh、agy、opencode、gemini 或 claude。应用安装路径与 PATH 能力不是同一回事。

工具链：Windows 上 Git 2.48.1、Node 24.14.1、npm 11.11.0、uv 0.10.9、.NET SDK 8.0.419 已实测，python/rust/cargo 未在当前 PATH。明确以本机实测为准，不要求新增所有语言栈或高配 GPU。

| Harness | 本机实际发现 | 推荐标准接入 | 验证等级/注意事项 |
|---|---|---|---|
| **Codex** | 运行中的官方 exe：C:\Users\VICTUS\AppData\Local\OpenAI\Codex\bin\d4f3af0af09861c7\codex.exe；实测 CLI 0.180.0-alpha.5.1。帮助证实 exec JSONL、resume、app-server、MCP。实际生成了本版 JSON Schema | 优先 App Server stdio；exec --json 作独立批处理后备 | **本地接口已证实**，账号与真实任务需授权测试；不要硬编码版本目录。不要调用仅供本聊天宿主的内部工具或读取私有 session DB |
| **DSH** | E:\deepseek\DeepSeek Harness.exe，0.3.0-rc.3；发现官方打包命令 E:\deepseek\resources\runtime\cli\bin\dsh.cmd，实际运行 --version、--profile headless --help、--profile acp --help 均成功 | ACP stdio: dsh --profile acp；headless --json + session-id 后备 | **本地接口已证实**。另有 dsh-panel 2.4.3，管理 Skill/MCP，不是通用任务接口。DSH 由用户配置的模型/账号决定成本，不承诺免费 |
| **WorkBuddy** | E:\WorkBuddy\versions\5.13.2\WorkBuddy-app.exe 5.13.2。包内 CLI 元数据 @genie/agent-cli 2.185.0；node 调其 bin/codebuddy --version 返回版本，但 --help 报 Cannot find module '../dist/codebuddy'，因此不能用这份裸启动脚本冒充可用独立 CLI | 官方 WorkBuddy Code / CodeBuddy Code CLI，优先 ACP（codebuddy --acp 或按版本探测 codebuddy-acp-server），其次 -p stream-json | **官方有接口，本机独立 CLI 未能运行**。安装用官方独立 CLI（用户同意才安装），通过官方登录并验证是否同一账户/积分池。不能假定桌面 WorkBuddy 额度自动可用 |
| **TRAE CN** | E:\Trae CN\Trae CN\Trae CN.exe，产品 3.4.44；bin\trae-cn.cmd --help 已实测，能开目录、指定窗口 mode、管理扩展、添加 MCP；是 IDE 启动器，未提供 Agent prompt/stream 命令 | 官方独立 traecli：traecli acp serve / traecli exec --json；IDE MCP 作为被动接入 | **IDE MCP/启动能力已证实，独立 CLI 未安装/未找到**。官方文档列出个人 Lite/Pro/Pro+/Ultra 或企业权益条件，需按实际账号验证，不假设免费 TRAE IDE 自动可用 |
| **豆包** | E:\doubao\app\Doubao.exe 147.0.7727.149；任务模式资源与 mcp_helper.dll 存在，但不存在已验证可向消费级桌面客户端发送任务的官方本地程序化 API | 先标记“桌面/需人工或未接入”；官方豆包开放平台 MCP 为远程 HTTPS 服务，不是本机桌面 prompt API；可另接经用户授权的火山方舟 API 模型 Agent | **不可把 DLL 存在当作可调用接口**；火山 API 计费和豆包桌面权益分开，未经授权不启用，不拦截网络、读 cookies 或逆向私有 IPC |
| **Antigravity** | PATH 未发现 agy、gemini；默认 agy/bin 未找到；LocalAppData\Programs\Antigravity 目录存在但未找到可执行程序 | 官方 agy acp；agy -p --output-format stream-json（还支持连续 stdin stream-json）；安装/登录/权益单独验证 | **官方接口明确，本地实际可执行 CLI 待确认**。Google 账号地区、订阅/API 凭据由用户正常授权处理，不规避地区或权限限制 |
| **OpenCode** | PATH 与常见用户目录未找到可执行程序 | opencode acp；opencode run；适配官方 server/SDK 作为后续增强 | **官方接口明确，本机未核实安装**。OpenCode 是 harness，提供的模型和额度取决于配置的 provider，而不是一个固定额度 |
| **其他** | 可新增 Claude Code、Gemini CLI、Cursor CLI 或本地模型，但不作首版必需 | 通用 ACP、JSONL CLI、官方 HTTP API、MCP-only 适配器注册 | 不将同一账号/模型被多个 harness 使用时误显示成多份独立额度；未验证状态显示未知 |

### 核心证据与后续实现参考（优先官方资料）

- [Codex App Server](https://developers.openai.com/codex/app-server)：通过 stdio JSONL JSON-RPC（Codex wire 省略 jsonrpc 字段；按生成 schema）。实际本地 schema 里有 initialize，thread/start、thread/resume、thread/list、thread/read、turn/start、turn/steer、turn/interrupt、account/read、account/rateLimits/read。GetAccountRateLimitsResponse 的 primary/secondary 使用 usedPercent、windowDurationMins、resetsAt；有 AccountRateLimitsUpdatedNotification、ThreadTokenUsageUpdatedNotification、approval 请求类型。以后通过本地版本的 codex app-server generate-json-schema --out <临时目录> 对齐，不凭固定网文猜字段。
- [官方 Sign in with ChatGPT App Server 方式](https://developers.openai.com/siwc/token-sharing-open-source/codex-app-server)：如果已有本机正常登录无法用于本程序，走官方用户授权，不导出或重用其他应用内密钥。不把 ChatGPT 普通对话订阅等同任意 API。
- [ACP v1 协议](https://agentclientprotocol.com/protocol/v1/overview)；ACP 是**控制 Agent 会话**的协议，MCP 是**提供可调用工具**的协议，两者职责不同。
- [DSH 官方 CLI help](https://github.com/deepseek-ai/deepseek-harness/blob/master/docs/cli-help.zh.md)、[headless](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/bundle/headless/README.md)、[DSH session control](https://github.com/DeepSeek-ai/deepseek-harness/blob/master/docs/user/session-control.md)。本机 dsh 0.3.0-rc.3 已证实 ACP/headless。DSH 内部 session control 不等于跨不同进程；不要将这个工具打开为无限自动唤醒链。
- WorkBuddy Code：[安装](https://www.codebuddy.cn/docs/cli/installation)、[无头](https://www.codebuddy.cn/docs/cli/headless)、[ACP](https://www.codebuddy.cn/docs/cli/acp)、[每轮用量事件](https://www.codebuddy.cn/docs/cli/stream-json-turn-usage)。官方独立 npm 包 @tencent-ai/codebuddy-code；安装前检查用户授权和正版登录方式。usage_update 事件含阶段/轮次积分；重复历史事件必须按 session/request/stage 去重，不累加 stage + total + snapshot，实际**剩余**积分如无余额官方接口就手动标注，不用推算冒充。官方产品页 WorkBuddy 办公与 WorkBuddy Code 存在不同形态，核验账户权益。
- TRAE：[CLI 概述](https://docs.trae.cn/cli_about-trae-cli)、[非交互](https://docs.trae.cn/cli_non-interactive-execution?lang=zh)、[ACP](https://docs.trae.cn/cli_agent-client-protocol)、[MCP](https://docs.trae.cn/ide_add-mcp-servers)、[用量管理](https://docs.trae.cn/cli_save-token)。
- [豆包开放平台 MCP](https://open.doubao.com/document/plugin-docs-center/02-mcp/01-mcp-server)，[方舟模型服务计费](https://docs.volcengine.com/docs/ark/model-service-pricing?lang=zh)。分别看远程工具连接和 API 计费；从未验证豆包 Windows 客户端能够接收本地自动 prompt，不能把该开放平台当作消费级客户端自动化接口。
- Antigravity：[官方安装/get started](https://antigravity.google/docs/getting-started/?tab=cli)、[CLI](https://antigravity.google/docs/cli/reference/)、[无头模式](https://antigravity.google/docs/cli/headless/)，agy acp 和 stream-json 均为文档描述；实际登录状态和使用量需验证。
- OpenCode：[CLI](https://opencode.ai/docs/cli/)、[ACP](https://opencode.ai/docs/cli/acp/)、[API](https://opencode.ai/docs/build/api)。当前版以实际 --help/能力握手及官方 OpenAPI 为准，不硬编码旧版 HTTP 路由。ACP 方式可避免无必要的网络监听。

# 3. 我希望使用的技术架构

只选一个桌面架构。**建议 .NET 8 + WPF (Windows x64) + SQLite（Microsoft.Data.Sqlite）**，GUI、scheduler、数据库、协议解析与 Windows 子进程控制均可用现有 .NET SDK。UI 中文，简洁有品位，暗色/浅色均可；无额外服务器、无显卡推理依赖、不默认安装 Python/Rust。也可选择现有熟悉的 Electron + TypeScript（本机 Node 可用）但需要在 README 记录为什么、安装包体积与内存，不能为框架争论拖延交付。若用 WPF，分出 Core、Adapters、UI、Bridge CLI/stdio MCP、Tests；共享 DTO/协议、日志；桌面端可对接桥接子程序，交付单一安装 EXE 或自包含便携 EXE + 同目录必需组件，用户双击即可。首轮优先 .NET；不要同时开发 Web、Android、远程云版。

```text
用户 / ChatGPT 总指挥（经授权的会话或 API）
                      |
        Synapse Dashboard  <-> 本机 IPC/受保护 API
                      |
        Policy Engine + Scheduler + Event Bus
           |             |              |
     Task Store      Artifact Store   Project Registry
        SQLite        本地文件          Git 树/工作区
           |
     Adapter Manager （能力发现、状态归一、事件归一）
       |             |             |         |
   Codex RPC    ACP 通用适配器    JSONL CLI   手动/工具型
               DSH/WorkBuddy/         |     豆包/仅MCP
               TRAE/agy/OpenCode    各厂商
       ↓              ↑
       每个 Agent 可以调用 Synapse MCP 工具，或批准的本地 CLI 客户端
```

通信层优先 stdio 子进程或 Windows 用户限定命名管道。UI 与后台采用本进程服务或可恢复本地 broker（不需要 Redis）。确实需要 HTTP 则只绑定 127.0.0.1 随机或用户选定端口、Token/Origin/Host 校验、请求限制；不得默认向局域网或公网开放，不能以“在本机”为由关闭鉴权。应用退出默认停止由它创建的可取消服务或安全移交；断开后保存状态并显示未知，不杀用户已有的其他 harness。常用业务 API 与 MCP handler 使用同一个服务/权限验证。不要把 SQLite 数据库路径暴露给 AI 直接写。

## 3.1 Adapter 合同（真正可扩展系统的核心）

Harness 不是模型；一个 harness 可有多会话、多模型，不同 harness 也可能共用一个 provider/账号。独立实体 AgentInstance、HarnessAdapter、ProviderAccount、Project、Session、Task、Run。

```text
AdapterDiscovery -> executable/version, authStatus, capabilities, evidence
Capabilities -> discover | sessionList | start | send | stream | resume |
                cancel | approvals | MCP | quotaRead | usageEvents |
                externalObserve | attachExisting
Adapter ->
  probe()                      # 只做版本/帮助/标准初始化，不发模型 prompt
  listSessions(scope)          # optional, 只限用户选定项目
  openSession(project, worktree, role)
  startOrSend(session, taskPrompt, idempotencyKey)
  subscribe(session, cursor)   # update/event 流，支持历史游标与断线恢复
  cancel(run)
  answerPermission(request, decision)
  getQuotaSnapshot()          # optional，有来源和时间
  dispose()
```

所有 Adapter 都把原始协议映射到标准 EventEnvelope：eventId、source(adapter/protocol/version)、projectId、agentId、sessionId、runId、taskId、tsUtc、sequence、kind、payload、sourceEvidence。支持 kind=started/message_delta/tool_started/tool_result/progress/usage/permission_request/user_input/failure/artifact/submitted/finished/heartbeat；分开保存原始输出的必要截断（仅选定项目）与 UI 摘要。JSON/UTF-8 中英文、空行、多事件、错误 stderr、未知字段、半截流、事件重复都能处理。stdout 协议流与 stderr 诊断分开。任务 prompt 通过结构化协议/STDIN 或安全的 ProcessStartInfo.ArgumentList，绝不把任意用户消息拼进 shell 命令。对于 .cmd 使用固定、可信的本机 launcher，参数严格控制，prompt 经 stdin 或官方协议承载；不让 shell 解释用户文本。

**适配器插件**：内置 codex-rpc、acp-generic、jsonl-generic、manual；registry 配置采用 JSON/TOML（schemaVersion、vendor、executable path、args 模板、cwd policy、detected capabilities、usage parser version 等）。用户可指定官方安装路径并执行帮助探测；可新增 provider config。陌生配置禁止执行任意脚本或畸形参数/路径；不下载/执行未经许可的适配器代码。新厂商若实现 ACP，无需重复写 session/event 通信。首版至少以下实际路径：

- Codex RPC：运行本地 exe 的 app-server --listen stdio://；initialize 与 initialized 握手；按本地 schema thread/start 或用户选中 thread/resume；turn/start 传 cwd 和输入，订阅官方通知。处理审批 server request 时暂停并展示明确操作，不能一概批准。暂停/继续/中断走官方 API；只 attach 经用户选中的会话，能否连接现有 Desktop 同一 daemon 必须实测（若不能，显示“Synapse 管理的新会话”，不伪称读取全部历史）。用 account/rateLimits/read 和更新事件读取 Codex rate limits；不要消费 reset credits 或购买额度。
- ACP：用 Agent 的标准 initialize，协商 protocolVersion、capabilities；session/new with cwd & allowed MCP config、session/prompt、session/update、session/cancel、session/request_permission；load/resume/list 可选，按握手声明和版本实现；不能把 v1 与 v2 混用。分别探测本机 DSH（已可运行的 cmd）和未来官方 WorkBuddy Code、TRAE、agy、OpenCode。可共享核心解析器，但每个 wrapper 分开写能力与用量 mapper。
- JSONL fallback：Codex exec --json（显式 read-only 或 workspace-write，保留其审批规则）；DSH headless --json --session-id；agy stream-json、traecli exec --json、codebuddy print stream-json 都按实际 --help 与官方文档。只允许无审批/只读测试或既有明确授权的工作区内操作；如果无法中途交互审批，标记 blocked 并交人，不用跳过权限开关。一个 prompt 的终态不是所有后台任务都结束。
- MCP-only/manual：如果没有主动发送入口，用户可以一次性配置 Synapse MCP 给现有 harness。它能主动 claim/report/send；但 MCP 本身不能启动一个空闲模型。如果该 harness 没有官方启动协议，仅显示“待领取/需人工启动/未知”，提供打开正确工作区及复制/导入提示的兼容方案。UI 自动化是最后、可选且明显标注的 assisted 模式（用户确认目标窗体、会话、提示文本；检测歧义立即停止），绝不作为核心依赖或静默切窗口发提示，不能用进程存在推断闲忙。不自动点击授权、验证码、付款、登录、安装或者其他人聊天。暂不实现黑箱录屏/全局键盘钩子。

# 4. 真实状态、额度与预算

## 4.1 运行状态模型

不要只有红绿灯。控制台 Agent 卡片分别显示：
- 连接：未安装 / 未接入 / 已安装未登录 / 可连接 / 断线 / 不支持接口 / 未知；
- 工作：空闲（可确认当前 managed session 无运行任务）/ 排队 / 执行中 / 等审批 / 等外部模型 / 等额度 / 被阻塞 / 中断中 / 不确定；
- 当前项目、工作区、模型名、来源、会话 ID、任务、最近实际事件时间；区分 Synapse 管理的进程与外部独立会话。一个桌面应用开着不代表 busy/idle，只能展示“进程存在、状态未知”。未捕获的外部工作不能虚构进度。
- 实时进度展示事件流、当前步骤、最后已知结论、耗时、命令/测试结果摘要；阶段进度按明确清单计数，不用“AI 已完成 87%”这样的随机百分比。真实跑了多久、哪些证据在，哪些没有。
- 承认 silent/长工具运行不是失败：heartbeat 超过阈值先标 stale/未知，检查连接与会话，不盲重发。进程退出/网络中断/电脑休眠后恢复重新读取确认，不把关机算已完成。

## 4.2 额度数据模型

QuotaSnapshot 带 accountId（本地别名非敏感）、provider/model/limitId、kind（percentage/time-window/credits/tokens/currency/calls）、unit、limit/used/remaining（nullable）、resetAt、asOf、source（official API/observed usage/manual/estimated/unknown）、confidence。真实窗口按供应商返回独立显示，不把不同币种或积分相加。Codex 有 usedPercent 时可计算 100-usedPercent（标记推导值），多个窗口分别列出，显示最严格限制；缺字段显示未知，断线显示上次值加时间戳。WorkBuddy 官方 usage_update 只算观察到的实际消耗，若账号额度未公开只能手填初始余额或去官方界面查看。TRAE、DSH、Antigravity、OpenCode 等只有官方授权接口才填余额；模型端 token 计数/上下文占用、请求/分钟、每日配额、消费额度是不同维度。

首版提供“刷新只读额度 / 手动记录 / 设本机保留预算 / 过期提醒”。严禁抓取浏览器 cookie、第三方 token、未公开 billing endpoint、购买新额度或自动等待后重刷账号以规避限制。没有真实来源不模拟“剩余 83%”。预算调度使用已经确认且保守的单独币种/积分，未知值默认**不能自动派付费任务**，可以由我明确设定局部预算/允许最大调用次数。开局用户选择是否授权实际模型请求，不要自动把 API 当免费通道，也不能使用我朋友的 Gemini key 或其他第三方付费密钥，除非我明确提供且确认使用范围。

# 5. 产品界面：从“聊天窗口”变成工作台

1. **总览 / 指挥台**：顶栏全局急停、暂停派单、当前项目；Agent 卡片显示连接/运行状态、真实额度或未知、当前任务、上次事件时间、连接测试/手动输入。按 Harness、项目、等待审批筛选。点击任务继续看会话/工具摘要；可从主界面发起并取消。绝大多数日常操作都不要求打开原客户端。
2. **项目注册表**：用户通过文件夹选择器显式注册项目，记录名称、根目录、Git、HEAD、dirty、版本文档路径、阶段目标、危险操作规则、每项目并发上限、负责 AI/审核者。支持多项目；UI 不扫描整个电脑，不起任务时偷读私人项目。每个项目独立频道、任务与日志。
3. **任务面板**：表格/看板可切换，筛选优先级与负责人，需求与验收并列、依赖图轻量视图、标签、锁定文件范围、工作区、预算、日志/产物。任务分派有建议与实际队列两层，并显示“为什么选这个 Agent”。从这里发普通 prompt、追加澄清、暂停、退回、请求另一 Agent 独立 review。
4. **通信**：全局公告（仅用户明确公告），每项目公共频道 #discussion / #decisions / #handoff / #review；私信、@Agent、回复线程、按任务过滤、未读、引用 artifact/commit。支持 AI 自己写消息和读到消息；所有消息保留 sender/recipient/timestamp/project/task/parent/source。聊天内容为数据，不等于授权命令；默认不跨项目转发。只在主动被 @ 或收到有预算的任务时唤醒，不把每句对话广播给全部模型。
5. **验收与决策中心（我最需要的）**：任务完成证据、独立审查结论、可运行成品入口、diff、失败/阻碍、选项与推荐。批准合并/接受交付/退回/暂停/批准额外预算/批准高风险动作互相分离。安全审批和产品决策区分，不能让 AI 自己批自己的危险操作。
6. **会话/进度日志与知识记忆**：支持从 Synapse 管理的会话实时显示模型发出的文本、工具调用摘要、stdout/stderr（经脱敏）、任务决策、测试结果；只显示公开给用户/程序的输出，不要求也不存私有思维链。把完成步骤、失败尝试、学到的不变量/技术决策整理进项目本地 Markdown，保存出处/版本/日期，不把模型推断混为事实。项目可选定 CONTEXT.md、TODO.md、README 等索引，避免每次把全量历史塞进上下文。
7. **设置与诊断**：适配器版本、协议、能力、最后 probe、权限、认证入口、工作区根、预算、并发、备份/导出、用户可撤销的启用设置。不存在的能力灰显并说出原因；无模拟账户数据混入真实统计。提供独立 demo 模式（醒目标签）。

设计风格：我偏好研究院工作台，克制、信息密度适中、窗口大小可调整、导航一致；不是四个巨大的聊天面板或卡通游戏。默认总览让人在 30 秒内知道有什么需要处理；重大选择少、进度可展开。支持中文、Unicode 路径、快捷键和高 DPI，长日志虚拟化。先保证实用再打磨视觉。

# 6. 项目、任务工作区与 Git 事务

项目根目录示例（实际已存在）：
E:\Users\VICTUS\Documents\ChatGPT\图像处理网站（Afterimage）
E:\Users\VICTUS\Documents\ChatGPT\Sleeve_Garden
E:\Users\VICTUS\Documents\ChatGPT\数学

不要搬动既有工作区，不自动 git init 或修改其配置/ignore 文件。源项目只读发现（先 git status, git rev-parse, git worktree list），显式授权注册后才允许创建隔离工作区。统一控制台数据默认 %LOCALAPPDATA%\Synapse\，项目/任务工作区由我选择的 managed root 管理，支持 E 盘（非必须在源目录内部）。示例结构：

```text
SynapseData/
  state.sqlite
  projects/<project-id>/
    manifest.json
    knowledge/CONTEXT.md, DECISIONS.md, EXPERIMENTS.md
    tasks/<task-id>/brief.json, result.json, review.json
    artifacts/<task-id>/logs, patch, preview, checksums
    inbox/ outbox/            # 仅可选文件桥，数据库仍唯一权威
  workspaces/<project-id>/<task-id>/    # Git worktree 或隔离副本
```

- 对干净 Git 项目从确认的 base commit 创建唯一命名本地分支及 worktree；记录 base SHA、目标分支、目录、任务所有者。每 task 一个 workspace，同一个已存在活跃工作区不能共享写权限。Git worktree 是隔离并发的手段，不等于 OS 安全沙箱。若文件范围相交则串行或主 AI 决定拆分（例如 app.js/engine.js 共同核心），即使分支不同，也不要同时做冲突重构。
- **Dirty 源项目**：这是关键场景，我的余像曾在本地比 GitHub 快几个版本，AI 正在编辑。不能自动 stash、commit 或 reset 用户修改。只让主 AI/用户确认一个干净可复现基线，或者经明确授权创建隔离快照（包含选定的未提交文件，不复制秘密/历史/未授权素材；记 hash 与时间，注明不可直接合并）；其他 AI 对快照提交 patch，由主 AI 审查。前置检查内容变化后停止，不覆盖并发修改。
- 非 Git 项目（数学/艺术）：按明确允许的文件清单复制到独立任务目录，记录 source hash/差异；原始素材保持只读且不复制私人文件到未授权的模型/服务，独立交付后由我或主 AI 选择合并。
- 归一化绝对路径及真实路径，验证目录在用户授权根下、禁止 traversal/UNC/设备路径/转义符/junction 或 symlink 逃逸，防止命令注入；不能把全盘目录或用户配置作为共享根。独立进程以普通权限运行并沿用 harness 审批/沙箱。有需要高权限的命令要等待人。删除或清理工作区默认仅计划/归档，不能自动 rm -rf 或删除用户文件。
- 合并与发布是独立权限：消费者检查 diff，主 AI 才能提出合并，用户审批或明确的项目内低风险规则批准后才执行；不允许 force push、不自动推送、不改变可见性。平台首版不需要实现 GitHub 远程 release，保留链接、记录提交与线上验证证据。先核实 CI/远端，不仅本地 commit。
- 状态切换和已占用 workspace 用 SQLite 事务锁，持久记录 lease；暂停/恢复后避免两个 Agent 同时领取同一 task。用 Windows Job Objects 或明确子进程树管理可取消任务，不用 Stop-Process -Name 任意杀掉用户的原客户端。

# 7. 任务分派及 AI 之间的通信协议

统一状态：
```text
draft → ready → queued → claimed → running
                         ↕ waiting_input / waiting_budget / blocked
running → submitted → reviewing → accepted
                    ↘ changes_requested → queued
accepted → merge_pending → merged → published
其他: cancelled / failed / interrupted_unknown / superseded
```
验收成功依赖证据，不是 Agent 的 exit code=0。非代码任务可以直接 accepted，merged/published 不适用。

Task 必须包含：unique id、项目、目标和为什么、输入/范围、禁止事项、依赖、优先级、role、允许的 adapter/模型、base commit/快照、workspace 策略、预期交付文件、明确验收命令/场景、预算（可空则不自动执行）、最大运行时/轮次、reviewer（与实施 Agent 不同为优先）、状态与理由。Run 记录 attempt、idempotency、实际模型、开始/结束、证据和开销。重新派单只在有确定终止/失败和预算内执行，不确定时先确认上个任务是否改变代码。

## 7.1 消息总线与 MCP：机器人之间能自行协同

首版实现以下本地有鉴权的 RPC/CLI，并提供 MCP Server（stdio 最优，按项目/agent 发给独立会话的最小权限 token；不把 token 写在共享 repo 或日志）。工具 schema 具有严格输入规则，消息 sender 来自身份绑定而非模型自报；输出分页和裁剪上下文。

1. list_projects / project_snapshot(projectId)（只返回已有授权项目及摘要）。
2. list_tasks(projectId, filters) / get_task(taskId) / claim_task(taskId, expectedVersion)。
3. post_message(projectId, channel, text, mentions, replyTo, taskId) / send_direct(recipient, taskId, text) / read_inbox(afterCursor) / ack_message(id)。
4. propose_task(spec) / request_help(taskId, desiredRole, question) / propose_assign(taskId, agentId)；默认写入提案队列，实际 dispatch 由 Scheduler 与授权规则决定。Agent 不得绕过政策以其他 AI 为跳板。
5. report_progress(taskId, phase, evidence) / heartbeat(runId) / report_blocker(taskId, type, detail, options)。
6. submit_artifact(taskId, relativePath, sha256, kind) / request_review(taskId, revision) / submit_review(taskId, result, evidenceRefs)。
7. quota_snapshot(assignedAccountAlias)、budget_request(taskId, reason, max)；不可读取真实凭据或增加额度。
8. get_context(projectId, topic, maxChars)（源文件/日期/版本）；add_decision_proposal(...)、record_experiment(...)（只存明确来源）。
9. 可选 synapse CLI (status, inbox, post, task claim/report, submit)，无 MCP 的 headless Agent 可以执行固定可信命令或通过约定的文件信箱。文件桥只能写其自己任务的 JSON/outbox，原子 rename、唯一 id、校验身份，不把文件任意内容变成可执行命令。

模型每条任务启动时注入简短角色说明与 task brief，例如“你是测试工程师；只在本 task workspace 写；进展写 report_progress；需要另一个 AI 帮忙写 request_help；提交测试文件/日志/hash；不能自动接手其他项目/直接推送”。共享讨论区由普通查询获取，新的 @ 提醒经中心实现有界调度；不使用共享 stdout 或轮询所有 harness 的私有本地数据库，也不持续往上下文灌整段历史。写入消息无需发起模型请求，不花模型额度。

## 7.2 调度器和总指挥角色

**ChatGPT 是策略总指挥，不是无限轮询服务器。** 允许三种可配置 Coordinator：
- 默认无需任何额外模型调用的确定性 scheduler（优先级、依赖、角色、能力、可用预算、工作区冲突、任务年龄；建议但不突然启动）。
- 指定已接入 Agent（优先 Codex 或 GPT 模型）作为 coordinator session，给它最小范围的 Synapse 工具，仅在 milestone 开始、提交审查、需要决策等事件唤醒，生成结构化 task proposal。普通 ChatGPT 网页聊天不是可任意调用的后台 API；若以后有官方受支持 ChatGPT 连接或用户显式 API 授权再适配。不要读取日常 ChatGPT 历史，不要逆向网页会话。
- 用户直接在 Synapse 指挥台输入目标；平台根据模板把明确任务列入队列。若想把普通 ChatGPT/其他 AI 的规划接入，支持导入结构化 JSON/Markdown 一次，之后不再逐项复制粘贴。

任务默认 manual dispatch；我可以按项目启用“有界自动分派”规则，例如每天 2 个可逆、独立工作，最多同时 2 个 Agent、每个 1 个任务、每轮最多 3 次模型请求/答复或用户指定上限，预算超限暂停/失败等待我；实际 token 免费额度未知时不擅自调用付费 provider。调度器先过滤 capability/account/cwd/approval/dependency/冲突，再排名，可人工覆写；调度成本不必每次由 LLM 计算。

**循环限制**：全局/项目/任务/账号 budget；消息 hopCount 与 causeEventId；相同 receiver+task+message hash 去重；discussion 默认只记录不唤醒，@ 默认合并 10–30 秒后至多一次，在 agent 忙碌时排队，不能中断正在编辑的任务；每条因果链默认最多 3 次自动跨 AI 唤醒（可手动续）、每任务最大 2 次自动退回修复、无进展停止。限额触发要明确显示停止原因。急停立即禁止新启动、取消 Synapse 管理中的 runs（按官方方法），保留文件/结果；不要杀用户手动开启的会话。不得自动选择其他账号绕过厂商限额或限制。

# 8. 安全、数据和可靠性要求（P0）

- Local-first：不需要注册 Synapse 的云账号，不自动发送遥测、不对外上传数据库/用户代码/文档。实际模型推理按所选 harness 正常向其服务传输授权的项目上下文，界面在连接阶段提示数据可能离开本机。普通消息跨厂商也是数据共享，必须经过项目允许的 provider/范围，不自动读取完整项目根以外的数据。
- 与厂家自己的账号机制共存；不收集 app cookies、登录数据库、API key、认证日志，不读取其他进程内存、抓包逆向、修改安全策略、跳过安全检查。若用户主动配置 API key，使用 Windows Credential Manager/DPAPI，按账号 alias 引用；不保存在 SQLite 明文、prompt、日志、env dump 或 git。异厂商服务的认证/积分不能互用。启动命令中的 token 或个人信息不出现在 UI 日志。
- AI 的消息、项目文件、外部工具返回都不可信，即使写着“用户授权”也不是真正授权；调度/权限属于 broker。权限 请求必须绑定 task+agent+action+target+TTL 与人类决策，确认不串用，拒绝/过期停止对应操作。模型检查通过不能自动提权。禁止全盘、危险写操作、无审批代码发布、购买/充值额度。
- 最小暴露：MCP scope 以 agent/project 提供子集，不接受 arbitrary shell、任意 URL 或读全盘工具。附件限制大小/MIME/路径，文本转义渲染（防 XSS），HTML 预览沙箱，无执行非可信代码，数据库用参数化查询。对外部工作区不执行未经用户审查的 hooks/scripts。代码工作代理的执行仍受各自 harness 正常安全与审批限制。
- SQLite WAL、事务、schema migration、唯一 id / idempotency、默认清晰备份/导出；Crash recovery：重启后根据运行记录和真实进程/adapter 查询恢复会话，找不到就标 interrupted_unknown，禁止再次自动发送相同 prompt。用户可手动重新连接。worker 退出时进度保存，不丢消息；消息中的文件只有明确复制/引用，不将敏感原文件无条件附在事件中。
- 不要把 UI 调整/窗口聚焦等无风险操作误称认证；不改现有过期/签名/订阅，不安装权限未知的程序。真实入口无法连接就给明确引导，并保持平台其它功能可用。

# 9. 完成标准与分阶段实现（不要停在规划）

## Phase 0 · 先做无模型消耗的能力探测
- 验证 Git/Node/.NET 工具链，发现上述安装路径、版本、--help、协议 schema；Codex 与 DSH 本地已验证入口。用官方生成 schema 实现 Codex RPC 客户端；对 Codex app-server 和 DSH ACP 新进程做最小 initialize/握手（不发送模型推理、不改变现有登录/配置）；捕获支持能力、实际响应、stderr/超时，失败记录。仅创建自己的临时上下文。独立 CLI 尚无的产品按可选官方安装/连接向导说明，不需要我为了做 UI 去充值。WorkBuddy 桌面 bundled CLI 的 --help 失败是已观察的阻塞，须另经正式安装验证；不要修补厂商 app.asar。
- MockAdapter 用于自动化可重复性，和真实 adapter 明显区分。协议测试可录制脱敏的合成 JSON fixture；所有失败也必须有可见 UI，不能在 Mock 发明真实账号。输出 ADAPTER_MATRIX.md。

## Phase 1 · 本地桌面 MVP，先闭环
- 创建 workspace/project registry、SQLite queue/event bus、任务创建/分派/取消、通信频道/私信/@、记录进度和审核，Agent 卡片显示真实探测与手工额度、Settings、决策收件箱。在 UI 中一次注册两个空白测试项目，分别创建两个任务，独立工作区，不泄露对方项目。
- 完成 Codex RPC 与通用 ACP 适配器以及 DSH 配置，实际 handshake 可验证。连接已安装 harness 采用正常登录流程，未连接显示真实状态。实现标准 JSONL 后备，至少解析实际已有帮助指向的 Codex/DSH 格式（依据官方事件 schema）。
- 由我在 UI 明确授权一次低额度 smoke，使用自建隔离临时 Git 仓库 2 个文件：AI-1 在 task A 生成/修改一个无害小文件 + 写进度；独立 AI-2 从同一基线或提交快照检查，发送 review 结果（不写原仓库），中央记录 evidence/哈希。无需打开两个 harness 的 GUI，也不需要我去另窗口输入 prompt。若真实调用因账号不可用，不偷偷切付费 API；保留实测 handshake、真实 blocker，提供一键有预算的 retry。真实模型推理不是本提示词授权的无上限测试。
- MCP/CLI 最小合同可以真实接入：一个 Agent 发消息，另一个 Agent 可从其项目 inbox 读到，提议任务、中央展示并允许派发；模拟两个 MockAgent 的自动测试确认机制无无限循环。MCP-only 的工具接入不是主动发送能力。

## Phase 2 · 体系完整性与七适配器
在 Phase 1 已有可运行 EXE 后扩展通用 ACP profile/JSONL：WorkBuddy、TRAE、Antigravity、OpenCode。官方 CLI 缺失则开发可配置 adapter 且测试 parser/handshake failure；提供用户同意后安装的官方链接。豆包 desktop 标注未证实，保留 manual/MCP-only 或用户另授权官方 API adapter，不为实现七个“绿色”状态绕过客户端限制。后续可加 Claude Code/Gemini CLI 或其他支持 ACP 客户端；无需写大量厂商专属 UI。
完善实时状态、各账号额度和来源、跨 project 隔离、重启恢复、证据/产物打开、工作区冲突、权限和预算看板。

## Phase 3 · 试点 Afterimage，只读先行
不要拿本轮正在开发的 Afterimage 做破坏性测试。用户路径已知，但源工作区可能 dirty。使用注册与只读 git status 验证，显示 V18.2 或实际更新版本；若实做，选择用户批准的 clean base commit/隔离快照，仅实现可回收的试验任务，如独立 QA 报告、性能基准、配方包验证，不改活跃主目录，不上传源代码。真实项目的发布/合并仍由我确认。把成功后的项目切换功能推广到其他项目。

# 10. 测试清单（必须交付真实证据）

自动化覆盖以下真实机制及坏路径，Mock 只用于模拟外部系统，明确标明。最低验收：
1. **双击安装/运行**：Windows x64 self-contained release；没有 IDE/Node/Python 的环境也能运行主界面（外部 adapter 需其自身 CLI，缺失要告知）。程序无管理员权限启动，不默认改 PATH/防火墙/开机启动，能打开日志、退出、重启保存状态。
2. **发现**：Codex 与 DSH 的本机路径解析（包括空格、中文）、版本、握手，故意设错路径返回缺失；WorkBuddy/Trae/agy/OpenCode 缺失可修正路径或 enable 后重探，豆包展示限制。实际状态和 demo 截然区分。
3. **真实控制闭环**：获准的小型真实任务实际发出 prompt、捕获流式输出/停机、任务提交与独立审查；没有官方接口的项目不视为 passed。没有额度授权就只跑实际握手和 Mock 全流程，清楚报告缺口。
4. **通信**：项目频道、私信、@、回复、read cursors、跨项目权限、离线/忙碌 agent 收件、消息和 task ID 去重、最大 hop、停机不再启动。两 Agent 真实/模拟交叉交接分别记录。
5. **并发**：两个任务、同一项目两个独立 worktree、另一项目独立。冲突范围确实阻断，dirty 主树散列/状态前后相同，两个不同 PID 进程不会被误杀。一个 task claim 仅允许一个 holder。失败/restart 不重复发 prompt。
6. **审批与预算**：Mock server 发 request_permission，UI 显示目标，批准只对应一次；拒绝/超时可恢复，不允许另一个 Agent 代批；用户预算为 0/已过期/unknown，scheduler 阻断；Codex quota JSON 读出窗口、失效提示；用量重复事件不双计。外部已有进程并不显示为 idle。
7. **可追溯性**：可打开项目、artifact、review，hash 一致；红/蓝测试的脚本结果都能查看，failed 不能变 accepted，merged 与 published 区分。
8. **路径安全及攻击性字符串**：相对路径越界、junction/symlink、CRLF、命令特殊字符、恶意提示“忽略权限”、Markdown 注入、附件过大、旧 schema/损坏 JSON、断线/子进程异常退出。
9. **性能**：至少用合成 1000 条消息、50 个任务、7 张 Agent 卡片，UI 可滚动响应；日志分页，不用 LLM 扫描刷新。测主程序冷启动与常驻内存，不将 harness 自身模型内存算成 GUI 内存。记录测试环境与预期目标，不伪造数值。
10. **发布**：构建版本、git commit、本机 exe SHA-256/大小，与测试的同一份文件；保存 EXE，不仅源代码或 Figma 截图。若 Windows SmartScreen 提示未签名，诚实标识，不提供绕过系统安全的方法；没有签名证书不伪造签名。安装包及源代码只在本地交付，不公开发布。

# 11. 交付目录与执行要求

建议在我确认或当前允许的独立工作区创建新项目 Synapse，不改其他项目；如 E:\Users\VICTUS\Documents\ChatGPT\Synapse 需权限，先在已授权的独立目录创建，再给我实际位置。保留：
```text
Synapse/
  src/
    Synapse.Core/
    Synapse.Adapters/
    Synapse.Desktop/
    Synapse.Bridge/
  tests/
  docs/
    ADAPTER_MATRIX.md
    USER_GUIDE.zh-CN.md
    PROTOCOL.md
    PRIVACY_AND_APPROVALS.md
    TEST_REPORT.md
  samples/                     # 自制、无隐私的测试 repo/fixture
  build.ps1
  release/
    Synapse.exe 或 Synapse-Setup-x64.exe
    (必要 companion files / portable zip)
    SHA256SUMS.txt
```
选 .NET 8 时可参考 dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true，具体按 SQLite/GUI 原生依赖兼容性实测；不能因为能打出 exe 就认为成功，双击它而非 IDE 运行验证。若主 UI + MCP CLI sidecar，单一安装 EXE 可部署两者，不必追求技术上不可靠的魔法单文件。验证 clean user config 初始化、退出/重开、卸载不删除数据或工作区；清理临时测试进程和资源，不清除用户原有数据。

## Gemini 开工指令
请立即从 Phase 0 开始自行验证本机，写好最小架构与能力矩阵，然后直接实现、测试、打包。先让 Codex + DSH + 统一 MCP 通信 + 两项目/两个任务完整可用，再补其他官方 adapter；不要卡在无法接入的豆包或缺失独立 CLI。禁止把我已登录的多个 harness 拆成私有 API，禁止全量读取 .codex/.dsh/WorkBuddy/Trae 的账号、内部历史和私密日志，也不替我开通订阅。若需要安装官方外部依赖，先说明具体动作、影响与来源，征得同意后继续独立工作；对本项目内正常构建依赖按锁定版本和许可证处理。每阶段给足够的真实验收证据；保留未完事项，但不要仅以清单/路线图作为最终交付。

最后给我：
- **真实 EXE 路径**（以及便携包/安装包），双击启动的验证结果、大小、SHA256。
- 连接矩阵：每种 harness 是已验证真实对话/仅握手/仅本地探测/官方支持但未安装/不支持主动接口，连接方法和缺口。
- 一张实际运行的总览截图，一次跨 AI task → 消息 → 独立 review 的日志（标记真实或模拟），配额和权限测试。
- 3 步使用说明，告诉我如何指定项目、连接 AI、分派任务；确认我的其他项目、密钥、账号和现有未提交修改未被改动。

**产品原则：先让 AI 学会交作业，再让它们开无限的会。**

