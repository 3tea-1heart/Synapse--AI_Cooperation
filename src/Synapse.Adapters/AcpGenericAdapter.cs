using System.Diagnostics;
using System.Text.Json;
using Synapse.Core;

namespace Synapse.Adapters;

public sealed class AcpGenericAdapter : IHarnessAdapter
{
    public string AdapterId { get; }
    public string DisplayName { get; }
    public string HarnessId { get; }
    public string Protocol => "acp-v1-stdio";
    public bool IsDemo => false;

    private readonly string[] _candidatePaths;
    private readonly string[] _pathNames;
    private readonly string[] _acpArgs;
    private readonly string _installHint;

    public AcpGenericAdapter(
        string adapterId,
        string displayName,
        string harnessId,
        string[] candidatePaths,
        string[] pathNames,
        string[] acpArgs,
        string installHint)
    {
        AdapterId = adapterId;
        DisplayName = displayName;
        HarnessId = harnessId;
        _candidatePaths = candidatePaths;
        _pathNames = pathNames;
        _acpArgs = acpArgs;
        _installHint = installHint;
    }

    public static AcpGenericAdapter CreateDsh() => new(
        adapterId: "dsh-acp",
        displayName: "DeepSeek Harness (ACP v1)",
        harnessId: "dsh",
        candidatePaths: [@"E:\deepseek\resources\runtime\cli\bin\dsh.cmd"],
        pathNames: ["dsh.cmd", "dsh.exe"],
        acpArgs: ["--profile", "acp"],
        installHint: "请确认已安装 DeepSeek Harness 并指定 resources\\runtime\\cli\\bin\\dsh.cmd");

    public static AcpGenericAdapter CreateWorkBuddyCode() => new(
        adapterId: "workbuddy-acp",
        displayName: "WorkBuddy Code (ACP)",
        harnessId: "workbuddy",
        candidatePaths: [],
        pathNames: ["codebuddy.cmd", "codebuddy.exe", "codebuddy-acp-server.exe"],
        acpArgs: ["--acp"],
        installHint: "本机 WorkBuddy 桌面包内 CLI 无法独立运行；如需自动化请用户授权安装官方 @tencent-ai/codebuddy-code 并登录。");

    public static AcpGenericAdapter CreateTraeCli() => new(
        adapterId: "trae-acp",
        displayName: "TRAE CLI (ACP)",
        harnessId: "trae",
        candidatePaths: [],
        pathNames: ["traecli.exe", "traecli.cmd"],
        acpArgs: ["acp", "serve"],
        installHint: "本机已安装 TRAE CN 桌面 IDE（仅启动/MCP 能力）；如需主动下发任务，请安装官方 traecli 并验证账号权益。");

    public static AcpGenericAdapter CreateAntigravityCli() => new(
        adapterId: "antigravity-acp",
        displayName: "Antigravity CLI (ACP)",
        harnessId: "antigravity",
        candidatePaths: [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe")],
        pathNames: ["agy.exe", "agy.cmd"],
        acpArgs: ["acp"],
        installHint: "本机已发现 Antigravity 桌面客户端，但未找到独立 agy CLI。安装官方 agy CLI 并登录后可在此重探启用。");

    public static AcpGenericAdapter CreateOpenCode() => new(
        adapterId: "opencode-acp",
        displayName: "OpenCode (ACP)",
        harnessId: "opencode",
        candidatePaths: [],
        pathNames: ["opencode.exe", "opencode.cmd"],
        acpArgs: ["acp"],
        installHint: "本机未安装 OpenCode；安装后可在设置中指定路径并重探。");

    public string? DiscoverExecutable(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return File.Exists(overridePath) ? Path.GetFullPath(overridePath) : null;
        foreach (var p in _candidatePaths)
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return Path.GetFullPath(p);
        return SafeProcessLauncher.FindOnPath(_pathNames);
    }

    public async Task<AdapterDiscovery> ProbeAsync(string? executableOverride, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var exe = DiscoverExecutable(executableOverride);
        if (exe is null)
        {
            return new AdapterDiscovery(
                AdapterId, DisplayName, Protocol, executableOverride, null,
                ConnectionState.NotInstalled, AdapterCapabilities.Discover,
                "未探测到独立可执行 CLI", _installHint, now);
        }

        try
        {
            var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = isCmd
                ? SafeProcessLauncher.CreateTrustedCmdScript(exe, _acpArgs)
                : SafeProcessLauncher.CreateDirect(exe, _acpArgs);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, null, ConnectionState.Disconnected, AdapterCapabilities.Discover, "启动失败", "无法启动 ACP 进程", now);

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                var req = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = 1,
                        clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false },
                        clientInfo = new { name = "synapse", title = "Synapse Console", version = "0.1.0" }
                    }
                });
                await proc.StandardInput.WriteLineAsync(req.AsMemory(), cts.Token);
                await proc.StandardInput.FlushAsync(cts.Token);

                while (!cts.IsCancellationRequested)
                {
                    var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (TryParseInitializeResponse(line, out var protoVer, out var agentName, out var agentVer, out var caps))
                    {
                        var ev = $"ACP initialize 成功; protocolVersion={protoVer}; agent={agentName} {agentVer}";
                        return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, agentVer,
                            ConnectionState.Connected, caps, ev, null, now);
                    }
                }
                return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, null,
                    ConnectionState.Disconnected, AdapterCapabilities.Discover,
                    "进程未返回 ACP initialize 响应", _installHint, now);
            }
            finally
            {
                SafeProcessLauncher.KillProcessTreeSafe(proc);
            }
        }
        catch (Exception ex)
        {
            return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, null,
                ConnectionState.Disconnected, AdapterCapabilities.Discover,
                "握手异常", PathSecurity.RedactSecrets(ex.Message), now);
        }
    }

    public static bool TryParseInitializeResponse(string line, out int protocolVersion, out string agentName, out string? agentVersion, out AdapterCapabilities caps)
    {
        protocolVersion = 0;
        agentName = "unknown";
        agentVersion = null;
        caps = AdapterCapabilities.Discover;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object) return false;
            if (res.TryGetProperty("protocolVersion", out var pv) && pv.TryGetInt32(out var pvi)) protocolVersion = pvi;
            if (res.TryGetProperty("agentInfo", out var ai) && ai.ValueKind == JsonValueKind.Object)
            {
                agentName = ai.TryGetProperty("name", out var n) ? n.GetString() ?? "acp-agent" : "acp-agent";
                agentVersion = ai.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            caps = AdapterCapabilities.Discover | AdapterCapabilities.Start | AdapterCapabilities.Send |
                   AdapterCapabilities.Stream | AdapterCapabilities.Cancel | AdapterCapabilities.Approvals;
            if (res.TryGetProperty("agentCapabilities", out var ac) && ac.ValueKind == JsonValueKind.Object)
            {
                if (ac.TryGetProperty("mcpCapabilities", out _)) caps |= AdapterCapabilities.Mcp;
                if (ac.TryGetProperty("sessionCapabilities", out var sc) && sc.ValueKind == JsonValueKind.Object)
                {
                    if (sc.TryGetProperty("list", out _)) caps |= AdapterCapabilities.SessionList;
                    if (sc.TryGetProperty("resume", out _)) caps |= AdapterCapabilities.Resume;
                }
            }
            return protocolVersion > 0;
        }
        catch
        {
            return false;
        }
    }

    public Task<(ProviderAccount? Account, IReadOnlyList<QuotaSnapshot> Quotas)> ReadQuotaSnapshotAsync(string? executableOverride, CancellationToken ct = default)
    {
        // Standard ACP v1 does not define a provider-agnostic remaining balance API.
        var unknown = new QuotaSnapshot(
            Id: $"q-{HarnessId}-unknown",
            AccountId: $"acc-{HarnessId}",
            Provider: HarnessId,
            Model: null,
            LimitId: "balance",
            Kind: QuotaKind.Currency,
            Unit: "unknown",
            Limit: null,
            Used: null,
            Remaining: null,
            IsRemainingDerived: false,
            ResetAtUtc: null,
            AsOfUtc: DateTimeOffset.UtcNow,
            Source: QuotaSource.Unknown,
            Confidence: "unknown",
            Note: "ACP v1 未提供公开剩余额度接口；请按实际 provider 或手动预算管控",
            IsDemo: false);
        return Task.FromResult<(ProviderAccount?, IReadOnlyList<QuotaSnapshot>)>((null, [unknown]));
    }

    public Task<AdapterRunResult> RunTaskAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct = default)
    {
        var exe = DiscoverExecutable(request.ExecutableOverride);
        if (exe is null)
            return Task.FromResult(new AdapterRunResult(false, null, null, "独立 CLI 未安装", "not_installed"));
        return RunAcpPromptAsync(exe, request, onEvent, ct);
    }

    private async Task<AdapterRunResult> RunAcpPromptAsync(string exe, AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct)
    {
        var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = isCmd
            ? SafeProcessLauncher.CreateTrustedCmdScript(exe, _acpArgs, request.WorkspacePath)
            : SafeProcessLauncher.CreateDirect(exe, _acpArgs, request.WorkspacePath);
        using var proc = Process.Start(psi);
        if (proc is null) return new AdapterRunResult(false, null, null, "无法启动 ACP 进程", "spawn_failed");

        string? sessionId = request.SessionId;
        try
        {
            using var reg = ct.Register(() => SafeProcessLauncher.KillProcessTreeSafe(proc));
            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { protocolVersion = 1, clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }, clientInfo = new { name = "synapse", version = "0.1.0" } }
            }).AsMemory(), ct);
            await proc.StandardInput.FlushAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && root.TryGetProperty("result", out var res))
                {
                    var id = idEl.GetInt32();
                    if (id == 1)
                    {
                        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id = 2,
                            method = "session/new",
                            @params = new { cwd = request.WorkspacePath, mcpServers = Array.Empty<object>() }
                        }).AsMemory(), ct);
                        await proc.StandardInput.FlushAsync(ct);
                    }
                    else if (id == 2 && res.TryGetProperty("sessionId", out var sidEl))
                    {
                        sessionId = sidEl.GetString();
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, EventKind.Started, line, $"ACP 会话已创建: {sessionId}", AdapterId));
                        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id = 3,
                            method = "session/prompt",
                            @params = new { sessionId, prompt = new[] { new { type = "text", text = request.Prompt } } }
                        }).AsMemory(), ct);
                        await proc.StandardInput.FlushAsync(ct);
                    }
                    else if (id == 3)
                    {
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, EventKind.Finished, line, "ACP prompt 完成", AdapterId));
                        return new AdapterRunResult(true, 0, sessionId, "ACP prompt 完成", null);
                    }
                }
                else if (root.TryGetProperty("method", out var mEl))
                {
                    var method = mEl.GetString() ?? "";
                    if (method == "session/request_permission")
                    {
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, EventKind.PermissionRequest, line, "ACP 请求人工审批", AdapterId));
                        return new AdapterRunResult(false, null, sessionId, "等待人工审批", "approval_required");
                    }
                    if (method == "session/update")
                    {
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, EventKind.MessageDelta, line, "收到 ACP 更新流", AdapterId));
                    }
                }
            }
            return new AdapterRunResult(false, proc.HasExited ? proc.ExitCode : null, sessionId, "ACP 流意外结束", "stream_closed");
        }
        catch (OperationCanceledException)
        {
            return new AdapterRunResult(false, null, sessionId, "已取消 ACP 运行", "cancelled");
        }
        finally
        {
            SafeProcessLauncher.KillProcessTreeSafe(proc);
        }
    }
}
