using System.Diagnostics;
using System.Text.Json;
using Synapse.Core;

namespace Synapse.Adapters;

/// <summary>
/// Safe JSONL event parser for CLI fallbacks (Codex exec --json, DSH headless --json,
/// WorkBuddy Code stream-json, TRAE exec --json, Antigravity stream-json).
/// Includes deduplication helper for WorkBuddy usage_update events (stage + total + snapshot).
/// </summary>
public static class JsonlEventParser
{
    public static EventEnvelope? ParseLine(string line, string adapterId, string projectId, string agentId, string runId, string taskId)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "unknown"
                : root.TryGetProperty("event", out var e) ? e.GetString() ?? "unknown"
                : "progress";

            var kind = type.ToLowerInvariant() switch
            {
                "started" or "session.started" or "turn.started" => EventKind.Started,
                "usage_update" or "usage" or "token_usage" => EventKind.Usage,
                "tool_call" or "tool_started" => EventKind.ToolStarted,
                "tool_result" => EventKind.ToolResult,
                "error" or "failed" => EventKind.Failure,
                "done" or "finished" or "turn.completed" or "result" => EventKind.Finished,
                "message" or "message_delta" or "assistant" or "text" => EventKind.MessageDelta,
                _ => EventKind.Progress
            };

            var summary = root.TryGetProperty("text", out var txt) ? txt.GetString() ?? type
                : root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString() ?? type
                : type;

            return new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", adapterId, "jsonl-cli", "1",
                projectId, agentId, null, runId, taskId, DateTimeOffset.UtcNow, 0, kind,
                PathSecurity.RedactSecrets(line), PathSecurity.RedactSecrets(summary), "jsonl-stdout");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Computes a stable dedup key for WorkBuddy/CodeBuddy usage_update events so repeated
    /// historical events or stage+total+snapshot records are never double-counted.
    /// Returns null if the event is a non-billable snapshot summary when stage events exist.
    /// </summary>
    public static (string? DedupKey, double? CreditsDelta) ParseCodeBuddyUsageUpdate(JsonElement root, SynapseStore store)
    {
        var sessionId = root.TryGetProperty("session_id", out var s) ? s.GetString() ?? "s" : "s";
        var requestId = root.TryGetProperty("request_id", out var r) ? r.GetString() ?? "r" : "r";
        var stage = root.TryGetProperty("stage", out var st) ? st.GetString() ?? "total" : "total";
        var dedupKey = $"wb:{sessionId}:{requestId}:{stage}";

        if (string.Equals(stage, "snapshot", StringComparison.OrdinalIgnoreCase))
            return (null, null); // Ignore cumulative snapshot to avoid double counting

        if (!store.TryRecordUsageDedupKey(dedupKey))
            return (null, null); // Duplicate historical replay

        double? credits = null;
        if (root.TryGetProperty("credits", out var c) && c.TryGetDouble(out var cv)) credits = cv;
        else if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object && u.TryGetProperty("credits", out var uc) && uc.TryGetDouble(out var ucv))
            credits = ucv;

        return (dedupKey, credits);
    }
}

public sealed class ManualMcpAdapter : IHarnessAdapter
{
    public string AdapterId { get; }
    public string DisplayName { get; }
    public string HarnessId { get; }
    public string Protocol => "manual-mcp-only";
    public bool IsDemo => false;

    private readonly string _knownExePath;
    private readonly string _processName;
    private readonly string _limitationNote;

    public ManualMcpAdapter(string adapterId, string displayName, string harnessId, string knownExePath, string processName, string limitationNote)
    {
        AdapterId = adapterId;
        DisplayName = displayName;
        HarnessId = harnessId;
        _knownExePath = knownExePath;
        _processName = processName;
        _limitationNote = limitationNote;
    }

    public static ManualMcpAdapter CreateDoubao() => new(
        "doubao-manual",
        "豆包桌面版 (Manual / MCP-only)",
        "doubao",
        @"E:\doubao\app\Doubao.exe",
        "Doubao",
        "消费级豆包桌面版无已证实的官方本地 prompt API（存在 mcp_helper.dll 不等于可调用接口）。严禁抓包/读 cookies/逆向 IPC。仅支持手动协作，或由用户另行授权火山方舟 HTTP API。");

    public Task<AdapterDiscovery> ProbeAsync(string? executableOverride, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var target = string.IsNullOrWhiteSpace(executableOverride) ? _knownExePath : executableOverride;
        var exists = File.Exists(target);
        var running = Process.GetProcessesByName(_processName).Length > 0;
        string? ver = null;
        if (exists)
        {
            try { ver = FileVersionInfo.GetVersionInfo(target).ProductVersion; } catch { }
        }

        // Spec rule: Desktop app running != idle/busy! Must report ProcessDetectedUnknown or UnsupportedInterface.
        var state = !exists ? ConnectionState.NotInstalled
            : running ? ConnectionState.ProcessDetectedUnknown
            : ConnectionState.UnsupportedInterface;

        var ev = exists
            ? $"桌面程序存在 ({ver ?? "unknown"}); 进程运行中={running}; 不支持主动下发提示词"
            : "未找到桌面可执行文件";

        return Task.FromResult(new AdapterDiscovery(
            AdapterId, DisplayName, Protocol, exists ? target : null, ver,
            state, AdapterCapabilities.Discover | AdapterCapabilities.ExternalObserve,
            ev, _limitationNote, now));
    }

    public Task<(ProviderAccount? Account, IReadOnlyList<QuotaSnapshot> Quotas)> ReadQuotaSnapshotAsync(string? executableOverride, CancellationToken ct = default) =>
        Task.FromResult<(ProviderAccount?, IReadOnlyList<QuotaSnapshot>)>((null,
        [
            new QuotaSnapshot($"q-{HarnessId}-unknown", $"acc-{HarnessId}", HarnessId, null, "desktop-quota",
                QuotaKind.Credits, "unknown", null, null, null, false, null, DateTimeOffset.UtcNow,
                QuotaSource.Unknown, "unknown", "桌面客户端无公开余额 API；请勿与火山方舟 API 计费混淆", false)
        ]));

    public Task<AdapterRunResult> RunTaskAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct = default) =>
        Task.FromResult(new AdapterRunResult(false, null, null, "不支持主动自动发送任务；请复制任务 brief 到桌面客户端手动执行，或改用已接入 MCP 的 harness。", "unsupported_interface"));
}

public sealed class MockAdapter : IHarnessAdapter
{
    public string AdapterId => "mock";
    public string DisplayName => "[DEMO] Mock 确定性模拟器";
    public string HarnessId => "mock";
    public string Protocol => "in-memory-mock";
    public bool IsDemo => true;

    public bool SimulatePermissionRequest { get; set; }
    public bool SimulateFailure { get; set; }

    public Task<AdapterDiscovery> ProbeAsync(string? executableOverride, CancellationToken ct = default) =>
        Task.FromResult(new AdapterDiscovery(
            AdapterId, DisplayName, Protocol, "in-memory", "1.0.0-mock",
            ConnectionState.Connected,
            AdapterCapabilities.Discover | AdapterCapabilities.Start | AdapterCapabilities.Send | AdapterCapabilities.Stream | AdapterCapabilities.Cancel | AdapterCapabilities.Approvals | AdapterCapabilities.Mcp | AdapterCapabilities.QuotaRead,
            "[DEMO] 进程内确定性模拟（不连接网络、不消耗任何真实额度）", null, DateTimeOffset.UtcNow, IsDemo: true));

    public Task<(ProviderAccount? Account, IReadOnlyList<QuotaSnapshot> Quotas)> ReadQuotaSnapshotAsync(string? executableOverride, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult<(ProviderAccount?, IReadOnlyList<QuotaSnapshot>)>(
            (new ProviderAccount("acc-demo-codex", "[DEMO] 合成账户", "mock", "demo", "synthetic", now, true),
            [new QuotaSnapshot("q-demo-mock", "acc-demo-codex", "mock", "mock-v1", "demo-window",
                QuotaKind.Percentage, "%", 100, 32, 68, true, now.AddHours(3), now, QuotaSource.Manual, "demo-synthetic", "仅演示", true)]));
    }

    public async Task<AdapterRunResult> RunTaskAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct = default)
    {
        await onEvent(Evt(request, EventKind.Started, "[DEMO] Mock 任务已启动"));
        await onEvent(Evt(request, EventKind.Progress, "[DEMO] 正在分析隔离工作区文件范围"));

        if (SimulatePermissionRequest)
        {
            await onEvent(Evt(request, EventKind.PermissionRequest, "[DEMO] 请求审批：写入隔离文件 mock-output.txt"));
            return new AdapterRunResult(false, null, $"mock-{request.RunId}", "等待人工审批（Mock）", "approval_required");
        }

        if (SimulateFailure)
        {
            await onEvent(Evt(request, EventKind.Failure, "[DEMO] 模拟构建失败（exit=1）"));
            return new AdapterRunResult(false, 1, $"mock-{request.RunId}", "Mock 模拟失败", "mock_failure");
        }

        if (Directory.Exists(request.WorkspacePath))
        {
            var outFile = PathSecurity.NormalizeAndValidateUnderRoot(request.WorkspacePath, "mock-deliverable.md");
            await File.WriteAllTextAsync(outFile, $"# [DEMO] Mock 产物\n\n- Task: `{request.TaskId}`\n- Agent: `{request.AgentId}`\n- Prompt 摘要: {request.Prompt.Split('\n').FirstOrDefault()}\n", ct);
            var sha = PathSecurity.ComputeFileSha256(outFile);
            await onEvent(Evt(request, EventKind.Artifact, $"[DEMO] 生成 mock-deliverable.md (sha256:{sha[..12]})"));
        }

        await onEvent(Evt(request, EventKind.Finished, "[DEMO] Mock 任务执行完毕"));
        return new AdapterRunResult(true, 0, $"mock-{request.RunId}", "[DEMO] Mock 完成（未消耗真实额度）", null);
    }

    private EventEnvelope Evt(AdapterTaskRequest req, EventKind kind, string summary) =>
        new($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1.0",
            req.ProjectId, req.AgentId, $"mock-{req.RunId}", req.RunId, req.TaskId, DateTimeOffset.UtcNow, 0,
            kind, "{}", summary, "mock", IsDemo: true);
}
