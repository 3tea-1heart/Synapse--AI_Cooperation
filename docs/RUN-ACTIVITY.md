# Synapse · 工作台运行状态预览

这是独立分支的 Windows x64 验收构建，未签名。请解压到新文件夹，不要覆盖旧版。可在解压目录的 PowerShell 中使用单独的数据目录启动。

```powershell
Get-FileHash .\Synapse.exe, .\Synapse.Bridge.exe -Algorithm SHA256
.\Synapse.exe --data-root "$PWD\preview-data"
```

核对同包 SHA256SUMS.txt 可检测解压损坏。预览数据目录只隔离 Synapse 自身的数据。已有客户端的启动探测、登录状态及外部模型调用仍取决于本机配置。发送真实提示词可能消耗额度。

## 看一次运行

1. 在工作台选择已注册项目，确认目标 AI、模型和权限，再发送。输入框上方显示本轮用时、已收到的事件数和最近一次更新距今多久。展开可核对项目、AI、所选模型、权限、运行编号和最近六次阶段变化。时间从本次发起运行算起。
2. 连接、回复、工具开始或返回、审批和结束各自显示。工具栏只给出类别，不展示原始命令、工具参数或隐藏推理。并发调用时，显示最近一次报告的阶段，不代表所有工具都结束了。
3. 安静超过 30 秒会提示状态待确认。可继续等，也可以请求停止。点击停止后等待适配器返回。收到部分输出后失败，会同时显示错误原因和已有内容。遇到审批请求，本轮结束，不能在此继续原会话。
4. 切换项目或筛选其他 AI 时，运行栏仍指向发起任务的上下文。回到原项目可继续查看回复。展开的记录只保留当前或最近一轮，不导入第三方客户端的历史会话。

## 验证范围

CI 在 Windows 构建桌面程序并运行离线测试，排除 LiveAdapters。覆盖模拟时钟、迟到事件、回复去重、异常与审批、Codex 结束状态、ACP 结束原因和模拟 ACP 子进程。运行证据见分支的 Actions。真机界面、真实账号握手、推理及人类验收需单独核对。

协议依据见 [Codex App Server](https://developers.openai.com/codex/app-server/)、[ACP 工具事件](https://agentclientprotocol.com/protocol/tool-calls) 和 [ACP 轮次](https://agentclientprotocol.com/protocol/prompt-turn)。未报告有效结束状态的适配器会标为无法确认。

## 2026-12-27 · Codex 工作交接

本次变更在独立分支 feat/codex-run-activity，涉及桌面工作台、事件类型、Codex 与 ACP 运行状态、离线测试与 Windows 预览构建。交接只记录本轮变更，未改写旧讨论板。尚未合并或正式发布。建议验收运行中切换项目、取消、静默和权限请求。
