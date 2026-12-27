using System.Diagnostics;
using System.Text.Json;
using Synapse.Core;

namespace Synapse.Adapters;

public sealed class CodexRpcAdapter : IHarnessAdapter
{
    public string AdapterId => "codex-rpc";
    public string DisplayName => "Codex (App Server RPC)";
    public string HarnessId => "codex";
    public string Protocol => "codex-app-server-stdio";
    public bool IsDemo => false;

    public static string? DiscoverCodexExecutable(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return File.Exists(overridePath) ? Path.GetFullPath(overridePath) : null;

        var onPath = SafeProcessLauncher.FindOnPath("codex.exe", "codex.cmd");
        if (onPath is not null) return onPath;

        // Dynamic scan (NEVER hardcode version hash directory!)
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var binRoot = Path.Combine(localApp, "OpenAI", "Codex", "bin");
        if (!Directory.Exists(binRoot)) return null;

        try
        {
            return Directory.EnumerateFiles(binRoot, "codex.exe", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public async Task<AdapterDiscovery> ProbeAsync(string? executableOverride, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var exe = DiscoverCodexExecutable(executableOverride);
        if (exe is null)
        {
            return new AdapterDiscovery(
                AdapterId, DisplayName, Protocol, executableOverride, null,
                ConnectionState.NotInstalled, AdapterCapabilities.Discover,
                "未找到 codex.exe（已检查覆盖路径、PATH 与 %LOCALAPPDATA%\\OpenAI\\Codex\\bin）",
                "请确认已安装 Codex Desktop 或指定官方 codex.exe 路径", now);
        }

        try
        {
            var psi = SafeProcessLauncher.CreateDirect(exe, ["app-server", "--listen", "stdio://"]);
            using var proc = Process.Start(psi);
            if (proc is null)
                return Failed(exe, "无法启动 codex app-server 进程", now);

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                await SendJsonLineAsync(proc.StandardInput, new
                {
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        clientInfo = new { name = "synapse", title = "Synapse Console", version = "0.1.0" },
                        capabilities = new { experimentalApi = true }
                    }
                }, cts.Token);

                string? version = null;
                bool initialized = false;
                string? planType = null;
                bool hasRateLimits = false;

                while (!cts.IsCancellationRequested)
                {
                    var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                        {
                            var id = idEl.GetInt32();
                            if (id == 1 && root.TryGetProperty("result", out var res))
                            {
                                initialized = true;
                                if (res.TryGetProperty("userAgent", out var ua))
                                    version = ua.GetString()?.Split(' ').FirstOrDefault();

                                await SendJsonLineAsync(proc.StandardInput, new { method = "initialized" }, cts.Token);
                                await SendJsonLineAsync(proc.StandardInput, new { id = 2, method = "account/read", @params = new { } }, cts.Token);
                                await SendJsonLineAsync(proc.StandardInput, new { id = 3, method = "account/rateLimits/read", @params = new { } }, cts.Token);
                            }
                            else if (id == 2 && root.TryGetProperty("result", out var accRes))
                            {
                                if (accRes.TryGetProperty("account", out var acc) && acc.TryGetProperty("planType", out var pt))
                                    planType = pt.GetString();
                            }
                            else if (id == 3 && root.TryGetProperty("result", out var rlRes))
                            {
                                hasRateLimits = rlRes.TryGetProperty("rateLimits", out _);
                                break;
                            }
                        }
                    }
                    catch (JsonException) { }
                }

                if (!initialized)
                    return Failed(exe, "initialize 握手未返回预期响应", now);

                var caps = AdapterCapabilities.Discover | AdapterCapabilities.SessionList | AdapterCapabilities.Start |
                           AdapterCapabilities.Send | AdapterCapabilities.Stream | AdapterCapabilities.Resume |
                           AdapterCapabilities.Cancel | AdapterCapabilities.Approvals | AdapterCapabilities.Mcp |
                           (hasRateLimits ? AdapterCapabilities.QuotaRead : AdapterCapabilities.None);

                var evidence = PathSecurity.RedactSecrets($"initialize 成功; version={version ?? "unknown"}; plan={planType ?? "unknown"}; rateLimitsApi={hasRateLimits}");
                return new AdapterDiscovery(AdapterId, DisplayName, Protocol, exe, version,
                    ConnectionState.Connected, caps, evidence, null, now);
            }
            finally
            {
                SafeProcessLauncher.KillProcessTreeSafe(proc);
            }
        }
        catch (Exception ex)
        {
            return Failed(exe, PathSecurity.RedactSecrets(ex.Message), now);
        }
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(string? executableOverride, CancellationToken ct = default)
    {
        var exe = DiscoverCodexExecutable(executableOverride);
        if (exe is null) return [];
        var psi = SafeProcessLauncher.CreateDirect(exe, ["app-server", "--listen", "stdio://"]);
        using var proc = Process.Start(psi);
        if (proc is null) return [];
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await SendJsonLineAsync(proc.StandardInput, new
            {
                id = 1,
                method = "initialize",
                @params = new { clientInfo = new { name = "synapse", title = "Synapse Console", version = "0.2.0" }, capabilities = new { experimentalApi = true } }
            }, cts.Token);
            while (!cts.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) continue;
                if (idEl.GetInt32() == 1 && root.TryGetProperty("result", out _))
                {
                    await SendJsonLineAsync(proc.StandardInput, new { method = "initialized" }, cts.Token);
                    await SendJsonLineAsync(proc.StandardInput, new { id = 2, method = "model/list", @params = new { } }, cts.Token);
                }
                else if (idEl.GetInt32() == 2 && root.TryGetProperty("result", out var res) && res.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<string>();
                    foreach (var m in data.EnumerateArray())
                    {
                        if (m.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                            list.Add(idProp.GetString()!);
                    }
                    return list;
                }
            }
        }
        catch { }
        finally { SafeProcessLauncher.KillProcessTreeSafe(proc); }
        return [];
    }

    public async Task<(ProviderAccount? Account, IReadOnlyList<QuotaSnapshot> Quotas)> ReadQuotaSnapshotAsync(string? executableOverride, CancellationToken ct = default)
    {
        var exe = DiscoverCodexExecutable(executableOverride);
        if (exe is null) return (null, []);

        var psi = SafeProcessLauncher.CreateDirect(exe, ["app-server", "--listen", "stdio://"]);
        using var proc = Process.Start(psi);
        if (proc is null) return (null, []);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            await SendJsonLineAsync(proc.StandardInput, new
            {
                id = 1,
                method = "initialize",
                @params = new
                {
                    clientInfo = new { name = "synapse", title = "Synapse Console", version = "0.1.0" },
                    capabilities = new { experimentalApi = true }
                }
            }, cts.Token);

            ProviderAccount? account = null;
            var quotas = new List<QuotaSnapshot>();
            var now = DateTimeOffset.UtcNow;

            while (!cts.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) continue;
                    var id = idEl.GetInt32();
                    if (id == 1 && root.TryGetProperty("result", out _))
                    {
                        await SendJsonLineAsync(proc.StandardInput, new { method = "initialized" }, cts.Token);
                        await SendJsonLineAsync(proc.StandardInput, new { id = 2, method = "account/read", @params = new { } }, cts.Token);
                        await SendJsonLineAsync(proc.StandardInput, new { id = 3, method = "account/rateLimits/read", @params = new { } }, cts.Token);
                    }
                    else if (id == 2 && root.TryGetProperty("result", out var accRes))
                    {
                        var plan = accRes.TryGetProperty("account", out var a) && a.TryGetProperty("planType", out var pt) ? pt.GetString() : null;
                        var authType = accRes.TryGetProperty("account", out var a2) && a2.TryGetProperty("type", out var t) ? t.GetString() : "unknown";
                        account = new ProviderAccount("acc-codex-local", "Codex 本机账户", "openai", plan, authType ?? "unknown", now, IsDemo: false);
                    }
                    else if (id == 3 && root.TryGetProperty("result", out var rlRes))
                    {
                        quotas.AddRange(ParseRateLimitsJson(rlRes, "acc-codex-local", now));
                        break;
                    }
                }
                catch (JsonException) { }
            }
            return (account, quotas);
        }
        catch
        {
            return (null, []);
        }
        finally
        {
            SafeProcessLauncher.KillProcessTreeSafe(proc);
        }
    }

    /// <summary>Public parser aligned to Codex 0.180.0-alpha.5.1 GetAccountRateLimitsResponse schema.</summary>
    public static List<QuotaSnapshot> ParseRateLimitsJson(JsonElement result, string accountId, DateTimeOffset asOfUtc)
    {
        var list = new List<QuotaSnapshot>();
        if (!result.TryGetProperty("rateLimits", out var rl) || rl.ValueKind != JsonValueKind.Object)
            return list;

        var limitId = rl.TryGetProperty("limitId", out var lid) ? lid.GetString() ?? "codex" : "codex";
        AddWindow(rl, "primary", "5h 窗口", accountId, limitId, asOfUtc, list);
        AddWindow(rl, "secondary", "7d 窗口", accountId, limitId, asOfUtc, list);

        if (rl.TryGetProperty("credits", out var cred) && cred.ValueKind == JsonValueKind.Object)
        {
            double? bal = null;
            if (cred.TryGetProperty("balance", out var bEl) && bEl.ValueKind == JsonValueKind.String && double.TryParse(bEl.GetString(), out var parsed))
                bal = parsed;
            var unlimited = cred.TryGetProperty("unlimited", out var uEl) && uEl.ValueKind == JsonValueKind.True;
            list.Add(new QuotaSnapshot(
                Id: $"q-{accountId}-{limitId}-credits",
                AccountId: accountId,
                Provider: "openai",
                Model: null,
                LimitId: $"{limitId}/credits",
                Kind: QuotaKind.Credits,
                Unit: "credits",
                Limit: null,
                Used: null,
                Remaining: unlimited ? null : bal,
                IsRemainingDerived: false,
                ResetAtUtc: null,
                AsOfUtc: asOfUtc,
                Source: QuotaSource.OfficialApi,
                Confidence: "high",
                Note: unlimited ? "官方接口返回 unlimited" : "官方 account/rateLimits/read 返回余额",
                IsDemo: false));
        }
        return list;
    }

    private static void AddWindow(JsonElement rl, string prop, string label, string accountId, string limitId, DateTimeOffset asOfUtc, List<QuotaSnapshot> list)
    {
        if (!rl.TryGetProperty(prop, out var w) || w.ValueKind != JsonValueKind.Object) return;
        double? used = w.TryGetProperty("usedPercent", out var up) && up.TryGetDouble(out var d) ? d : null;
        int? mins = w.TryGetProperty("windowDurationMins", out var m) && m.TryGetInt32(out var mi) ? mi : null;
        DateTimeOffset? resetAt = w.TryGetProperty("resetsAt", out var ra) && ra.TryGetInt64(out var ts)
            ? DateTimeOffset.FromUnixTimeSeconds(ts)
            : null;
        double? remaining = used.HasValue ? Math.Max(0, 100.0 - used.Value) : null;
        var winLabel = mins.HasValue ? $"{mins.Value}m" : label;
        list.Add(new QuotaSnapshot(
            Id: $"q-{accountId}-{limitId}-{prop}",
            AccountId: accountId,
            Provider: "openai",
            Model: null,
            LimitId: $"{limitId}/{prop}({winLabel})",
            Kind: QuotaKind.Percentage,
            Unit: "%",
            Limit: 100,
            Used: used,
            Remaining: remaining,
            IsRemainingDerived: remaining.HasValue,
            ResetAtUtc: resetAt,
            AsOfUtc: asOfUtc,
            Source: QuotaSource.OfficialApi,
            Confidence: "high",
            Note: remaining.HasValue ? "usedPercent 来自官方接口，remaining=100-usedPercent 为推导值" : "官方接口缺少 usedPercent",
            IsDemo: false));
    }

    public Task<AdapterRunResult> RunTaskAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct = default)
    {
        // Safe guard: real model execution requires explicit user-authorized invocation from Desktop/Bridge.
        // Here we implement the full Codex app-server thread/start + turn/start + turn/interrupt protocol wired cleanly.
        return RunAppServerTurnAsync(request, onEvent, ct);
    }

    private async Task<AdapterRunResult> RunAppServerTurnAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct)
    {
        var exe = DiscoverCodexExecutable(request.ExecutableOverride);
        if (exe is null)
            return new AdapterRunResult(false, null, null, "未找到 codex.exe", "not_installed");

        var psi = SafeProcessLauncher.CreateDirect(exe, ["app-server", "--listen", "stdio://"], request.WorkspacePath);
        using var proc = Process.Start(psi);
        if (proc is null)
            return new AdapterRunResult(false, null, null, "无法启动 codex app-server", "spawn_failed");

        string? threadId = request.SessionId;
        string? turnId = null;
        try
        {
            using var reg = ct.Register(() =>
            {
                if (threadId is not null && turnId is not null)
                {
                    try { SendJsonLineAsync(proc.StandardInput, new { id = 99, method = "turn/interrupt", @params = new { threadId, turnId } }, CancellationToken.None).GetAwaiter().GetResult(); }
                    catch { }
                }
                SafeProcessLauncher.KillProcessTreeSafe(proc);
            });

            await SendJsonLineAsync(proc.StandardInput, new
            {
                id = 1,
                method = "initialize",
                @params = new { clientInfo = new { name = "synapse", title = "Synapse Console", version = "0.1.0" }, capabilities = new { experimentalApi = true } }
            }, ct);

            while (!ct.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                if (root.TryGetProperty("error", out var rpcError) && rpcError.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("id", out var rpcId) && rpcId.ValueKind == JsonValueKind.Number &&
                    rpcId.TryGetInt32(out var failedId) && failedId is 1 or 2 or 3)
                {
                    var reason = rpcError.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                        ? PathSecurity.RedactSecrets(msg.GetString()) : "Codex RPC 请求失败";
                    await onEvent(MakeEvent(request, EventKind.Failure, threadId, reason, "{}"));
                    return new AdapterRunResult(false, null, threadId, reason, "rpc_error");
                }
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && root.TryGetProperty("result", out var res))
                {
                    var id = idEl.GetInt32();
                    if (id == 1)
                    {
                        await SendJsonLineAsync(proc.StandardInput, new { method = "initialized" }, ct);
                        if (string.IsNullOrEmpty(threadId))
                        {
                            await SendJsonLineAsync(proc.StandardInput, new
                            {
                                id = 2,
                                method = "thread/start",
                                @params = new
                                {
                                    cwd = request.WorkspacePath,
                                    sandbox = request.ReadOnlySandbox ? "read-only" : "workspace-write",
                                    approvalPolicy = "on-request",
                                    model = request.ModelName,
                                    ephemeral = true
                                }
                            }, ct);
                        }
                        else
                        {
                            await StartTurnAsync(proc.StandardInput, threadId, request, ct);
                        }
                    }
                    else if (id == 2 && res.TryGetProperty("thread", out var thr) && thr.TryGetProperty("id", out var tid))
                    {
                        threadId = tid.GetString();
                        await onEvent(MakeEvent(request, EventKind.Started, threadId, $"已创建 Codex 会话 {threadId}", line));
                        await StartTurnAsync(proc.StandardInput, threadId!, request, ct);
                    }
                    else if (id == 3 && res.TryGetProperty("turn", out var turn) && turn.TryGetProperty("id", out var trid))
                    {
                        turnId = trid.GetString();
                    }
                }
                else if (root.TryGetProperty("method", out var mEl))
                {
                    var method = mEl.GetString() ?? "";
                    if (method.Contains("approval", StringComparison.OrdinalIgnoreCase) || method.Contains("requestUserInput", StringComparison.OrdinalIgnoreCase))
                    {
                        await onEvent(MakeEvent(request, EventKind.PermissionRequest, threadId, "Codex 请求人工审批", "{}"));
                        return new AdapterRunResult(false, null, threadId, $"等待人工审批: {method}", "approval_required");
                    }
                    if (ProtocolActivity.Tool(root) is { } tool)
                    {
                        await onEvent(MakeEvent(request, tool.Kind, threadId, tool.Summary, "{}"));
                        continue;
                    }
                    if (method == "item/agentMessage/delta" && root.TryGetProperty("params", out var dp) && dp.TryGetProperty("delta", out var dTxt))
                    {
                        await onEvent(MakeEvent(request, EventKind.MessageDelta, threadId, dTxt.GetString() ?? "", line));
                        continue;
                    }
                    if (method == "item/completed" && root.TryGetProperty("params", out var cp) && cp.TryGetProperty("item", out var item)
                        && item.TryGetProperty("type", out var it) && it.GetString() == "agentMessage")
                    {
                        var txt = item.TryGetProperty("text", out var tx) ? tx.GetString() ?? "Codex 回复完成" : "Codex 回复完成";
                        await onEvent(MakeEvent(request, EventKind.MessageSnapshot, threadId, txt, "{}"));
                        continue;
                    }
                    if (method == "account/rateLimits/updated")
                    {
                        await onEvent(MakeEvent(request, EventKind.Usage, threadId, "Codex 额度窗口已更新", line));
                        continue;
                    }
                    if (method == "turn/completed")
                    {
                        var outcome = ProtocolActivity.CodexEnd(root, threadId, turnId);
                        await onEvent(MakeEvent(request, outcome.Succeeded ? EventKind.Finished : EventKind.Failure,
                            threadId, outcome.Summary, "{}"));
                        return outcome;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            return new AdapterRunResult(false, proc.HasExited ? proc.ExitCode : null, threadId, "Codex 流意外结束", "stream_closed");
        }
        catch (OperationCanceledException)
        {
            return new AdapterRunResult(false, null, threadId, "已取消 Codex 运行", "cancelled");
        }
        finally
        {
            SafeProcessLauncher.KillProcessTreeSafe(proc);
        }
    }

    private static Task StartTurnAsync(StreamWriter stdin, string threadId, AdapterTaskRequest req, CancellationToken ct) =>
        SendJsonLineAsync(stdin, new
        {
            id = 3,
            method = "turn/start",
            @params = new
            {
                threadId,
                cwd = req.WorkspacePath,
                model = req.ModelName,
                effort = string.IsNullOrWhiteSpace(req.ReasoningEffort) || req.ReasoningEffort == "default" ? null : req.ReasoningEffort,
                input = new[] { new { type = "text", text = req.Prompt } }
            }
        }, ct);

    private EventEnvelope MakeEvent(AdapterTaskRequest req, EventKind kind, string? sessionId, string summary, string payload) =>
        new($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "0.180.0-alpha.5.1",
            req.ProjectId, req.AgentId, sessionId, req.RunId, req.TaskId, DateTimeOffset.UtcNow, 0,
            kind, PathSecurity.RedactSecrets(payload), PathSecurity.RedactSecrets(summary), "codex-app-server");

    private AdapterDiscovery Failed(string? exe, string reason, DateTimeOffset now) =>
        new(AdapterId, DisplayName, Protocol, exe, null, ConnectionState.Disconnected,
            AdapterCapabilities.Discover, "握手失败", reason, now);

    private static async Task SendJsonLineAsync(StreamWriter writer, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        await writer.WriteLineAsync(json.AsMemory(), ct);
        await writer.FlushAsync(ct);
    }
}
