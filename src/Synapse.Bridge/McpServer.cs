using System.Text.Json;
using Synapse.Core;

namespace Synapse.Bridge;

public sealed class McpServer
{
    private readonly SynapseService _service;
    private readonly string _plainToken;

    public McpServer(SynapseService service, string plainToken)
    {
        _service = service;
        _plainToken = plainToken;
        // Validate immediately at handshake time (re-validated on EVERY tool call for S03!)
        _ = service.AuthenticateToken(plainToken);
    }

    public string HandleJsonRpcLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : (JsonElement?)null;
        var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
        var @params = root.TryGetProperty("params", out var pEl) ? pEl : default;

        try
        {
            object? result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "synapse-mcp", version = "0.5.0" }
                },
                "notifications/initialized" => null,
                "ping" => new { },
                "tools/list" => new { tools = BuildToolCatalog() },
                "tools/call" => HandleToolCall(@params),
                _ => throw new InvalidOperationException($"不支持的 MCP 方法: {method}")
            };

            if (id is null) return string.Empty;
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
        }
        catch (Exception ex)
        {
            if (id is null) return string.Empty;
            return JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                error = new { code = -32000, message = PathSecurity.RedactSecrets(ex.Message) }
            });
        }
    }

    private object HandleToolCall(JsonElement @params)
    {
        var name = @params.GetProperty("name").GetString() ?? "";
        var args = @params.TryGetProperty("arguments", out var a) ? a : default;

        // S03 fix: Re-authenticate token (revocation, expiration, and fine-grained capability scope) on EVERY tool call!
        var requiredScope = name switch
        {
            "post_message" or "send_direct" or "ack_message" => "message:write",
            "claim_task" => "task:claim",
            "propose_task" or "request_help" or "report_progress" or "report_blocker" or "request_review" => "progress:write",
            "submit_artifact" => "artifact:submit",
            "submit_review" => "review:submit",
            _ => "read"
        };
        var token = _service.AuthenticateToken(_plainToken, requiredScope: requiredScope);
        var sender = token.AgentId;

        object payload = name switch
        {
            "list_projects" => _service.Store.ListProjects()
                .Where(p => token.ProjectId == "*" || string.Equals(p.ProjectId, token.ProjectId, StringComparison.OrdinalIgnoreCase))
                .Select(p => new { p.ProjectId, p.Name, p.IsGitRepo, p.Branch, p.IsDirty, p.PhaseGoal })
                .ToList(),

            "project_snapshot" => HandleProjectSnapshot(token, ReqStr(args, "projectId")),
            "list_tasks" => HandleListTasks(token, ReqStr(args, "projectId")),
            "get_task" => HandleGetTask(token, ReqStr(args, "taskId")),
            "claim_task" => HandleClaimTask(token, args),
            "post_message" => HandlePostMessage(token, args),
            "send_direct" => HandleSendDirect(token, args),
            "read_inbox" => HandleReadInbox(token, args),
            "ack_message" => HandleAckMessage(token, args),
            "propose_task" => _service.ProposeTask(
                EnsureProjectAllowed(token, ReqStr(args, "projectId")),
                sender,
                ReqStr(args, "title"),
                OptStr(args, "proposalType") ?? "new_task",
                OptStr(args, "targetTaskId"),
                OptStr(args, "suggestedAgentId")),
            "request_help" => _service.ProposeTask(
                EnsureTaskInProject(token, ReqStr(args, "taskId")),
                sender,
                $"请求协助 ({OptStr(args, "desiredRole") ?? "any"}): {ReqStr(args, "question")}",
                "help_request",
                ReqStr(args, "taskId")),
            "report_progress" => HandleReportProgress(token, args),
            "report_blocker" => HandleReportBlocker(token, args),
            "submit_artifact" => HandleSubmitArtifact(token, args),
            "request_review" => HandleRequestReview(token, args),
            "submit_review" => HandleSubmitReview(token, args),
            "quota_snapshot" => _service.Store.ListQuotas(includeDemo: false),
            "get_context" => HandleGetContext(token, args),
            _ => throw new InvalidOperationException($"未知工具: {name}")
        };

        return new
        {
            content = new[]
            {
                new { type = "text", text = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false }) }
            }
        };
    }

    private object HandleProjectSnapshot(AgentToken token, string projectId)
    {
        EnsureProjectAllowed(token, projectId);
        var p = _service.Store.GetProject(projectId) ?? throw new KeyNotFoundException("项目不存在");
        var tasks = _service.Store.ListTasks(projectId);
        return new
        {
            p.ProjectId,
            p.Name,
            p.IsGitRepo,
            p.Branch,
            p.HeadSha,
            p.IsDirty,
            p.PhaseGoal,
            taskCounts = tasks.GroupBy(t => t.State.ToString()).ToDictionary(g => g.Key, g => g.Count())
        };
    }

    private object HandleListTasks(AgentToken token, string projectId)
    {
        EnsureProjectAllowed(token, projectId);
        return _service.Store.ListTasks(projectId)
            .Select(t => new { t.TaskId, t.Title, state = t.State.ToString(), t.Version, t.Priority, t.Role, t.AssignedAgentId, t.ReviewerAgentId, t.WorkspacePath })
            .ToList();
    }

    private object HandleGetTask(AgentToken token, string taskId)
    {
        EnsureTaskInProject(token, taskId);
        return _service.Store.GetTask(taskId)!;
    }

    private object HandleClaimTask(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        // S02 fix: ALWAYS verify task belongs to token's authorized project before claiming!
        EnsureTaskInProject(token, tid);
        return FormatClaimResult(_service.ClaimTask(tid, token.AgentId, ReqInt(args, "expectedVersion")));
    }

    private object HandlePostMessage(AgentToken token, JsonElement args)
    {
        var pid = EnsureProjectAllowed(token, ReqStr(args, "projectId"));
        var taskId = OptStr(args, "taskId");
        if (!string.IsNullOrEmpty(taskId)) EnsureTaskInProject(token, taskId);
        var mentions = args.TryGetProperty("mentions", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList()
            : null;
        var hop = args.TryGetProperty("hopCount", out var h) && h.TryGetInt32(out var hi) ? hi : 0;
        return FormatPostResult(_service.PostMessage(pid, OptStr(args, "channel") ?? "discussion", token.AgentId, ReqStr(args, "text"),
            taskId: taskId, replyToMessageId: OptStr(args, "replyTo"), mentions: mentions, source: "mcp", hopCount: hop));
    }

    private object HandleSendDirect(AgentToken token, JsonElement args)
    {
        var taskId = OptStr(args, "taskId");
        var pid = !string.IsNullOrEmpty(taskId)
            ? EnsureTaskInProject(token, taskId)
            : EnsureProjectAllowed(token, OptStr(args, "projectId") ?? token.ProjectId);
        var recipient = ReqStr(args, "recipient");
        var hop = args.TryGetProperty("hopCount", out var h) && h.TryGetInt32(out var hi) ? hi : 0;
        return FormatPostResult(_service.PostMessage(pid, "direct", token.AgentId, ReqStr(args, "text"), recipientId: recipient, taskId: taskId, mentions: [recipient], source: "mcp", hopCount: hop));
    }

    private static object FormatClaimResult((bool Success, string? Error, TaskRecord? Task) res) => new
    {
        success = res.Success,
        error = res.Error,
        task = res.Task is null ? null : new { res.Task.TaskId, res.Task.Title, state = res.Task.State.ToString(), res.Task.Version, res.Task.ClaimedByAgentId, res.Task.LeaseExpiresAtUtc }
    };

    private static object FormatPostResult((bool Sent, MessageRecord? Message, string? Note) res) => new
    {
        sent = res.Sent,
        note = res.Note,
        messageId = res.Message?.MessageId,
        channel = res.Message?.Channel,
        senderId = res.Message?.SenderId,
        createdAtUtc = res.Message?.CreatedAtUtc
    };

    private object HandleReadInbox(AgentToken token, JsonElement args)
    {
        var pid = EnsureProjectAllowed(token, OptStr(args, "projectId") ?? token.ProjectId);
        long? after = args.TryGetProperty("afterCursor", out var ac) && ac.TryGetInt64(out var acl) ? acl : null;
        var msgs = _service.ReadInbox(pid, token.AgentId, after, 50);
        return msgs.Select(x => new { seq = x.Seq, x.Message.MessageId, x.Message.Channel, x.Message.SenderId, x.Message.RecipientId, x.Message.TaskId, x.Message.Body, x.Message.CreatedAtUtc }).ToList();
    }

    private object HandleAckMessage(AgentToken token, JsonElement args)
    {
        var pid = EnsureProjectAllowed(token, OptStr(args, "projectId") ?? token.ProjectId);
        var seq = ReqLong(args, "cursor");
        _service.AckMessage(pid, token.AgentId, seq);
        return new { acked = seq };
    }

    private object HandleReportProgress(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        EnsureTaskInProject(token, tid);
        _service.ReportProgress(tid, token.AgentId, ReqStr(args, "phase"), ReqStr(args, "evidence"), OptStr(args, "runId"));
        return new { ok = true };
    }

    private object HandleReportBlocker(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        EnsureTaskInProject(token, tid);
        _service.ReportBlocker(tid, token.AgentId, ReqStr(args, "type"), ReqStr(args, "detail"));
        return new { ok = true };
    }

    private object HandleSubmitArtifact(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        EnsureTaskInProject(token, tid);
        return _service.SubmitArtifact(tid, token.AgentId, ReqStr(args, "relativePath"), ReqStr(args, "sha256"), OptStr(args, "kind") ?? "patch");
    }

    private object HandleRequestReview(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        EnsureTaskInProject(token, tid);
        _service.RequestReview(tid, token.AgentId, OptStr(args, "revision") ?? "v1");
        return new { ok = true };
    }

    private object HandleSubmitReview(AgentToken token, JsonElement args)
    {
        var tid = ReqStr(args, "taskId");
        EnsureTaskInProject(token, tid);
        var passed = args.TryGetProperty("passed", out var p) && p.ValueKind == JsonValueKind.True;
        _service.SubmitReview(tid, token.AgentId, passed, ReqStr(args, "summary"));
        return new { ok = true, passed };
    }

    private object HandleGetContext(AgentToken token, JsonElement args)
    {
        var pid = EnsureProjectAllowed(token, ReqStr(args, "projectId"));
        var maxChars = args.TryGetProperty("maxChars", out var mc) && mc.TryGetInt32(out var mci) ? Math.Clamp(mci, 200, 8000) : 2000;
        var entries = _service.Store.ListKnowledge(pid);
        var text = string.Join("\n\n", entries.Select(e => $"## [{e.Category}] {e.Title}\n来源: {e.SourceRef}\n{e.Content}"));
        if (text.Length > maxChars) text = text[..maxChars] + "\n…(已截断)";
        return new { projectId = pid, count = entries.Count, content = text };
    }

    private static string EnsureProjectAllowed(AgentToken token, string projectId)
    {
        if (token.ProjectId != "*" && !string.Equals(token.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("跨项目访问被拒绝：无权访问该目标项目");
        return projectId;
    }

    private string EnsureTaskInProject(AgentToken token, string taskId)
    {
        var task = _service.Store.GetTask(taskId);
        // Never leak whether a task exists in another project
        if (task is null)
            throw new UnauthorizedAccessException("无权访问该任务或任务不存在");
        return EnsureProjectAllowed(token, task.ProjectId);
    }

    private static string ReqStr(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString()! : throw new ArgumentException($"缺少参数 {name}");

    private static string? OptStr(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int ReqInt(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.TryGetInt32(out var v) ? v : throw new ArgumentException($"缺少整数参数 {name}");

    private static long ReqLong(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.TryGetInt64(out var v) ? v : throw new ArgumentException($"缺少整数参数 {name}");

    private static object[] BuildToolCatalog() =>
    [
        Tool("list_projects", "列出当前令牌授权的项目摘要", new { }),
        Tool("project_snapshot", "读取指定项目的状态摘要与任务计数", new { projectId = new { type = "string" } }, ["projectId"]),
        Tool("list_tasks", "列出项目任务", new { projectId = new { type = "string" } }, ["projectId"]),
        Tool("get_task", "获取单个任务详情", new { taskId = new { type = "string" } }, ["taskId"]),
        Tool("claim_task", "按版本号原子认领任务", new { taskId = new { type = "string" }, expectedVersion = new { type = "integer" } }, ["taskId", "expectedVersion"]),
        Tool("post_message", "在项目公共频道（#discussion/#decisions/#handoff/#review）发消息", new { projectId = new { type = "string" }, channel = new { type = "string" }, text = new { type = "string" }, taskId = new { type = "string" }, replyTo = new { type = "string" }, hopCount = new { type = "integer" } }, ["projectId", "text"]),
        Tool("send_direct", "给其他 Agent 发送私信", new { recipient = new { type = "string" }, text = new { type = "string" }, projectId = new { type = "string" }, taskId = new { type = "string" }, hopCount = new { type = "integer" } }, ["recipient", "text"]),
        Tool("read_inbox", "按游标读取自己的收件箱与 @ 提醒", new { projectId = new { type = "string" }, afterCursor = new { type = "integer" } }),
        Tool("ack_message", "确认已读游标", new { projectId = new { type = "string" }, cursor = new { type = "integer" } }, ["cursor"]),
        Tool("propose_task", "向调度器提交新任务或分派提案（不会绕过权限直接执行）", new { projectId = new { type = "string" }, title = new { type = "string" }, proposalType = new { type = "string" }, targetTaskId = new { type = "string" }, suggestedAgentId = new { type = "string" } }, ["projectId", "title"]),
        Tool("request_help", "向指定角色请求协助", new { taskId = new { type = "string" }, desiredRole = new { type = "string" }, question = new { type = "string" } }, ["taskId", "question"]),
        Tool("report_progress", "汇报任务执行阶段与证据", new { taskId = new { type = "string" }, phase = new { type = "string" }, evidence = new { type = "string" }, runId = new { type = "string" } }, ["taskId", "phase", "evidence"]),
        Tool("report_blocker", "上报阻塞并生成待人类决策项", new { taskId = new { type = "string" }, type = new { type = "string" }, detail = new { type = "string" } }, ["taskId", "type", "detail"]),
        Tool("submit_artifact", "登记产物相对路径与 SHA-256", new { taskId = new { type = "string" }, relativePath = new { type = "string" }, sha256 = new { type = "string" }, kind = new { type = "string" } }, ["taskId", "relativePath", "sha256"]),
        Tool("request_review", "请求独立 reviewer 审查", new { taskId = new { type = "string" }, revision = new { type = "string" } }, ["taskId"]),
        Tool("submit_review", "提交独立审查结论（禁止自审）", new { taskId = new { type = "string" }, passed = new { type = "boolean" }, summary = new { type = "string" } }, ["taskId", "passed", "summary"]),
        Tool("quota_snapshot", "读取只读额度快照（不含敏感凭据）", new { }),
        Tool("get_context", "读取项目本地知识库摘要", new { projectId = new { type = "string" }, maxChars = new { type = "integer" } }, ["projectId"])
    ];

    private static object Tool(string name, string desc, object props, string[]? required = null) => new
    {
        name,
        description = desc,
        inputSchema = new { type = "object", properties = props, required = required ?? [] }
    };
}
