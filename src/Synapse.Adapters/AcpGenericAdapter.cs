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
    private readonly string[] _defaultModels;
    private readonly string? _loginCommand;
    private readonly bool _modelViaFlag;
    private readonly bool _modelViaConfig;
    public AcpSessionPool? Pool { get; private set; }

    public AcpGenericAdapter WithPool(AcpSessionPool pool)
    {
        Pool = pool;
        return this;
    }

    public AcpGenericAdapter(
        string adapterId,
        string displayName,
        string harnessId,
        string[] candidatePaths,
        string[] pathNames,
        string[] acpArgs,
        string installHint,
        string[]? defaultModels = null,
        string? loginCommand = null,
        bool modelViaFlag = false,
        bool modelViaConfig = false)
    {
        AdapterId = adapterId;
        DisplayName = displayName;
        HarnessId = harnessId;
        _candidatePaths = candidatePaths;
        _pathNames = pathNames;
        _acpArgs = acpArgs;
        _installHint = installHint;
        _defaultModels = defaultModels ?? [];
        _loginCommand = loginCommand;
        _modelViaFlag = modelViaFlag;
        _modelViaConfig = modelViaConfig;
    }

    public string? LoginCommand => _loginCommand;

    public async Task<IReadOnlyList<string>> ListModelsAsync(string? executableOverride, CancellationToken ct = default)
    {
        if (HarnessId is "workbuddy" or "trae" or "dsh")
        {
            var exe = DiscoverExecutable(executableOverride);
            if (exe is not null)
            {
                try
                {
                    var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
                    var psi = isCmd ? SafeProcessLauncher.CreateTrustedCmdScript(exe, _acpArgs) : SafeProcessLauncher.CreateDirect(exe, _acpArgs);
                    using var p = Process.Start(psi);
                    if (p is not null)
                    {
                        try
                        {
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            cts.CancelAfter(TimeSpan.FromSeconds(10));
                            await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                jsonrpc = "2.0", id = 1, method = "initialize",
                                @params = new { protocolVersion = 1, clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }, clientInfo = new { name = "synapse", version = "0.2.0" } }
                            }).AsMemory(), cts.Token);
                            await p.StandardInput.FlushAsync(cts.Token);
                            while (!cts.IsCancellationRequested)
                            {
                                var ln = await p.StandardOutput.ReadLineAsync(cts.Token);
                                if (ln is null) break;
                                using var doc = JsonDocument.Parse(ln);
                                var root = doc.RootElement;
                                if (root.TryGetProperty("id", out var idEl) && idEl.GetInt32() == 1)
                                {
                                    await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                                    {
                                        jsonrpc = "2.0", id = 2, method = "session/new",
                                        @params = new { cwd = Environment.CurrentDirectory, mcpServers = Array.Empty<object>() }
                                    }).AsMemory(), cts.Token);
                                    await p.StandardInput.FlushAsync(cts.Token);
                                }
                                else if (root.TryGetProperty("id", out var id2) && id2.GetInt32() == 2)
                                {
                                    var list = ExtractModelsFromSessionNew(root);
                                    if (list.Count > 0) return list;
                                    break;
                                }
                            }
                        }
                        finally { SafeProcessLauncher.KillProcessTreeSafe(p); }
                    }
                }
                catch { }
            }
        }
        return _defaultModels;
    }

    private static List<string> ExtractModelsFromSessionNew(JsonElement root)
    {
        var list = new List<string>();
        if (!root.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object) return list;
        // WorkBuddy/CodeBuddy shape: result.models.availableModels[].modelId
        if (res.TryGetProperty("models", out var mObj) && mObj.TryGetProperty("availableModels", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
                if (m.TryGetProperty("modelId", out var mid) && mid.ValueKind == JsonValueKind.String)
                    list.Add(mid.GetString()!);
        }
        // TRAE CLI shape: result.configOptions[id="model"].options[].value
        if (list.Count == 0 && res.TryGetProperty("configOptions", out var co) && co.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in co.EnumerateArray())
            {
                if (opt.TryGetProperty("id", out var id) && id.GetString() == "model"
                    && opt.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in opts.EnumerateArray())
                    {
                        if (o.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                            list.Add(v.GetString()!);
                        else if (o.TryGetProperty("options", out var nested) && nested.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var no in nested.EnumerateArray())
                                if (no.TryGetProperty("value", out var nv) && nv.ValueKind == JsonValueKind.String)
                                    list.Add(nv.GetString()!);
                        }
                    }
                }
            }
        }
        return list;
    }

    public static AcpGenericAdapter CreateDsh() => new(
        adapterId: "dsh-acp",
        displayName: "DeepSeek Harness (ACP v1)",
        harnessId: "dsh",
        candidatePaths: [@"E:\deepseek\resources\runtime\cli\bin\dsh.cmd"],
        pathNames: ["dsh.cmd", "dsh.exe"],
        acpArgs: ["--profile", "acp"],
        installHint: "请确认已安装 DeepSeek Harness 并指定 resources\\runtime\\cli\\bin\\dsh.cmd",
        defaultModels: ["default"]);

    public static AcpGenericAdapter CreateWorkBuddyCode() => new(
        adapterId: "workbuddy-acp",
        displayName: "WorkBuddy Code (ACP)",
        harnessId: "workbuddy",
        candidatePaths: [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codebuddy.cmd")],
        pathNames: ["codebuddy.cmd", "codebuddy.exe", "codebuddy-acp-server.exe"],
        acpArgs: ["--acp"],
        installHint: "请在终端运行 codebuddy 并输入 /login 完成登录（支持微信/Google/GitHub/iOA）。",
        defaultModels: ["kimi-k3.2-flash", "hy4.1-flash", "deepseek-v4.1-flash", "hy4std", "minimax-m4", "qwen4-max", "glm-5.4"],
        loginCommand: "codebuddy",
        modelViaFlag: true);

    public static AcpGenericAdapter CreateTraeCli() => new(
        adapterId: "trae-acp",
        displayName: "TRAE CLI (ACP)",
        harnessId: "trae",
        candidatePaths: [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TraeCLI", "bin", "traecli.cmd")],
        pathNames: ["traecli.exe", "traecli.cmd"],
        acpArgs: ["acp", "serve"],
        installHint: "请在终端运行 traecli 完成一次 TRAE 账号登录。",
        defaultModels: ["DeepSeek-V4.1-Flash-1214", "deepseek-v4.1-flash", "default"],
        loginCommand: "traecli",
        modelViaConfig: true);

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
                        // For harnesses requiring explicit login (codebuddy / traecli), run quick read-only auth check without sending any prompt
                        var authMissing = await CheckAuthRequiredAsync(exe, cts.Token);
                        var ev = $"ACP initialize 成功; protocolVersion={protoVer}; agent={agentName} {agentVer}";
                        if (authMissing is not null)
                        {
                            return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, agentVer,
                                ConnectionState.InstalledNotLoggedIn, caps, ev, authMissing, now);
                        }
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

    private async Task<string?> CheckAuthRequiredAsync(string exe, CancellationToken ct)
    {
        if (HarnessId == "trae")
        {
            try
            {
                var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
                var psi = isCmd
                    ? SafeProcessLauncher.CreateTrustedCmdScript(exe, ["login", "status"])
                    : SafeProcessLauncher.CreateDirect(exe, ["login", "status"]);
                using var p = Process.Start(psi);
                if (p is null) return null;
                var stdout = await p.StandardOutput.ReadToEndAsync(ct);
                var stderr = await p.StandardError.ReadToEndAsync(ct);
                p.WaitForExit(5000);
                if (p.ExitCode != 0 && (stderr.Contains("没有本地", StringComparison.Ordinal) || stdout.Contains("not logged", StringComparison.OrdinalIgnoreCase) || stderr.Contains("login", StringComparison.OrdinalIgnoreCase)))
                    return "CLI 已安装且 ACP 握手成功，但尚未登录；请点击“打开登录终端”运行 traecli 完成登录。";
            }
            catch { }
            return null;
        }
        if (HarnessId == "workbuddy")
        {
            try
            {
                var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
                var psi = isCmd
                    ? SafeProcessLauncher.CreateTrustedCmdScript(exe, ["--acp"])
                    : SafeProcessLauncher.CreateDirect(exe, ["--acp"]);
                using var p = Process.Start(psi);
                if (p is null) return null;
                try
                {
                    await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id = 1, method = "initialize",
                        @params = new { protocolVersion = 1, clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }, clientInfo = new { name = "synapse-authcheck", version = "0.2.0" } }
                    }).AsMemory(), ct);
                    await p.StandardInput.FlushAsync(ct);
                    using var ac = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    ac.CancelAfter(TimeSpan.FromSeconds(5));
                    while (!ac.IsCancellationRequested)
                    {
                        var ln = await p.StandardOutput.ReadLineAsync(ac.Token);
                        if (ln is null) break;
                        using var d = JsonDocument.Parse(ln);
                        if (d.RootElement.TryGetProperty("id", out var idEl) && idEl.GetInt32() == 1)
                        {
                            await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                jsonrpc = "2.0", id = 2, method = "session/new",
                                @params = new { cwd = Environment.CurrentDirectory, mcpServers = Array.Empty<object>() }
                            }).AsMemory(), ac.Token);
                            await p.StandardInput.FlushAsync(ac.Token);
                        }
                        else if (d.RootElement.TryGetProperty("id", out var id2) && id2.GetInt32() == 2)
                        {
                            if (ln.Contains("Authentication required", StringComparison.OrdinalIgnoreCase) || ln.Contains("\"category\":\"auth\"", StringComparison.OrdinalIgnoreCase))
                                return "CLI 已安装且 ACP 握手成功，但尚未登录；请点击“打开登录终端”运行 codebuddy 完成登录。";
                            return null;
                        }
                    }
                }
                finally { SafeProcessLauncher.KillProcessTreeSafe(p); }
            }
            catch { }
        }
        return null;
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
        // Use warm persistent ACP session pool when attached (avoids cold starts & repeated OAuth reads!)
        if (Pool is not null)
        {
            return Pool.RunTurnAsync(
                AdapterId, Protocol, exe, _acpArgs, _modelViaFlag, _modelViaConfig,
                setTraeModelOption: HarnessId is "trae" or "dsh",
                request, onEvent, ExtractAcpUpdateText, ExtractAcpErrorMessage, ct);
        }
        return RunAcpPromptAsync(exe, request, onEvent, ct);
    }

    private async Task<AdapterRunResult> RunAcpPromptAsync(string exe, AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct)
    {
        var launchArgs = new List<string>(_acpArgs);
        if (!string.IsNullOrWhiteSpace(request.ModelName) && request.ModelName != "default" && IsSafeModelSlug(request.ModelName))
        {
            if (_modelViaFlag) { launchArgs.Add("--model"); launchArgs.Add(request.ModelName); }
            else if (_modelViaConfig) { launchArgs.Add("-c"); launchArgs.Add($"model=\"{request.ModelName}\""); }
        }

        var isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = isCmd
            ? SafeProcessLauncher.CreateTrustedCmdScript(exe, launchArgs, request.WorkspacePath)
            : SafeProcessLauncher.CreateDirect(exe, launchArgs, request.WorkspacePath);
        using var proc = Process.Start(psi);
        if (proc is null) return new AdapterRunResult(false, null, null, "无法启动 ACP 进程", "spawn_failed");

        string? sessionId = request.SessionId;
        var stderrTail = new Queue<string>();
        var stderrGate = new object();
        var stderrTask = Task.Run(async () =>
        {
            try
            {
                string? errLine;
                while ((errLine = await proc.StandardError.ReadLineAsync()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(errLine)) continue;
                    lock (stderrGate)
                    {
                        stderrTail.Enqueue(PathSecurity.RedactSecrets(errLine));
                        while (stderrTail.Count > 8) stderrTail.Dequeue();
                    }
                }
            }
            catch { }
        });
        string GetStderrSummary()
        {
            lock (stderrGate) return stderrTail.Count == 0 ? "" : " | stderr: " + string.Join(" / ", stderrTail);
        }
        try
        {
            using var reg = ct.Register(() =>
            {
                // Graceful ACP session/cancel notification before killing process tree
                if (!string.IsNullOrEmpty(sessionId))
                {
                    try
                    {
                        var cancelMsg = JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            method = "session/cancel",
                            @params = new { sessionId }
                        });
                        proc.StandardInput.WriteLine(cancelMsg);
                        proc.StandardInput.Flush();
                        proc.WaitForExit(400);
                    }
                    catch { }
                }
                SafeProcessLauncher.KillProcessTreeSafe(proc);
            });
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
                        // For TRAE CLI, explicitly set selected model via ACP config option when specified
                        if (HarnessId == "trae" && !string.IsNullOrWhiteSpace(request.ModelName) && request.ModelName != "default" && IsSafeModelSlug(request.ModelName))
                        {
                            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                jsonrpc = "2.0",
                                id = 25,
                                method = "session/set_config_option",
                                @params = new { sessionId, configId = "model", value = request.ModelName }
                            }).AsMemory(), ct);
                            await proc.StandardInput.FlushAsync(ct);
                        }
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
                        var outcome = ProtocolActivity.AcpEnd(root, sessionId);
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid():N}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, outcome.Succeeded ? EventKind.Finished : EventKind.Failure,
                            "{}", outcome.Summary, AdapterId));
                        return outcome;
                    }
                }
                else if (root.TryGetProperty("id", out var errIdEl) && errIdEl.ValueKind == JsonValueKind.Number && root.TryGetProperty("error", out var idErrObj))
                {
                    var msg = ExtractAcpErrorMessage(idErrObj, line);
                    await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                        request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                        DateTimeOffset.UtcNow, 0, EventKind.Failure, line, msg, AdapterId));
                    return new AdapterRunResult(false, null, sessionId, msg, "acp_error");
                }
                else if (root.TryGetProperty("method", out var mEl))
                {
                    var method = mEl.GetString() ?? "";
                    if (method == "session/request_permission")
                    {
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, EventKind.PermissionRequest, "{}", "ACP 请求人工审批", AdapterId));
                        return new AdapterRunResult(false, null, sessionId, "等待人工审批", "approval_required");
                    }
                    if (method == "session/update")
                    {
                        if (ProtocolActivity.Tool(root) is { } tool)
                        {
                            await onEvent(new EventEnvelope($"evt-{Guid.NewGuid():N}", AdapterId, Protocol, "1",
                                request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                                DateTimeOffset.UtcNow, 0, tool.Kind, "{}", tool.Summary, AdapterId));
                            continue;
                        }
                        var delta = ExtractAcpUpdateText(root);
                        if (!string.IsNullOrEmpty(delta))
                        {
                            await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                                request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                                DateTimeOffset.UtcNow, 0, EventKind.MessageDelta, line, delta, AdapterId));
                        }
                    }
                }
                else if (root.TryGetProperty("error", out var errObj))
                {
                    var msg = ExtractAcpErrorMessage(errObj, line);
                    await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                        request.ProjectId, request.AgentId, sessionId, request.RunId, request.TaskId,
                        DateTimeOffset.UtcNow, 0, EventKind.Failure, line, msg, AdapterId));
                    return new AdapterRunResult(false, null, sessionId, msg, "acp_error");
                }
            }
            try { await Task.WhenAny(stderrTask, Task.Delay(300)); } catch { }
            ct.ThrowIfCancellationRequested();
            return new AdapterRunResult(false, proc.HasExited ? proc.ExitCode : null, sessionId, "ACP 流意外结束" + GetStderrSummary(), "stream_closed");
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

    private static string ExtractAcpUpdateText(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) return "";
        if (p.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            var updateKind = u.TryGetProperty("sessionUpdate", out var sk) ? sk.GetString() ?? "" : "";
            // Never display or persist private thinking chains (agent_thought_chunk)!
            if (updateKind.Contains("thought", StringComparison.OrdinalIgnoreCase))
                return "";
            if (updateKind == "agent_message_chunk")
            {
                if (u.TryGetProperty("content", out var mc) && mc.ValueKind == JsonValueKind.Object && mc.TryGetProperty("text", out var mct) && mct.ValueKind == JsonValueKind.String)
                    return mct.GetString() ?? "";
                return "";
            }
            // Non-message updates must not become reply text.
            return "";
        }
        if (p.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
            return d.GetString() ?? "";
        return "";
    }

    private static bool IsSafeModelSlug(string slug) =>
        slug.Length <= 80 && slug.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/');

    private static string ExtractAcpErrorMessage(JsonElement errObj, string fallback)
    {
        if (errObj.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("message", out var dm) && dm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dm.GetString()))
                return dm.GetString()!;
        }
        if (errObj.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
            return em.GetString()!;
        return fallback;
    }
}
