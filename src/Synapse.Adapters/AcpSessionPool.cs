using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Synapse.Core;

namespace Synapse.Adapters;

public sealed record AcpPoolSessionInfo(
    string AdapterId,
    string WorkspacePath,
    string ModelKey,
    string SessionId,
    int ProcessId,
    int TurnCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastUsedAtUtc);

/// <summary>
/// Thread-safe persistent ACP v1 stdio session pool.
/// Keeps warm subprocesses keyed by (adapterId, normalizedWorkspacePath, modelKey)
/// to avoid repeated cold starts and short-lived token re-reads, while enforcing strict
/// workspace/model isolation, per-session turn serialization, graceful session/cancel,
/// and automatic eviction on 401/auth failure or process exit.
/// </summary>
public sealed class AcpSessionPool : IDisposable
{
    private readonly ConcurrentDictionary<string, PooledAcpSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _createGate = new();
    private bool _disposed;

    public int ActiveCount => _sessions.Count;

    public IReadOnlyList<AcpPoolSessionInfo> GetStats() =>
        _sessions.Values
            .Where(s => !s.IsDead)
            .Select(s => new AcpPoolSessionInfo(
                s.AdapterId, s.WorkspacePath, s.ModelKey, s.SessionId,
                s.ProcessId, s.TurnCount, s.CreatedAtUtc, s.LastUsedAtUtc))
            .OrderByDescending(s => s.LastUsedAtUtc)
            .ToList();

    public static string BuildKey(string adapterId, string workspacePath, string? modelName)
    {
        var normWs = string.IsNullOrWhiteSpace(workspacePath)
            ? ""
            : Path.GetFullPath(workspacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        var model = string.IsNullOrWhiteSpace(modelName) ? "default" : modelName.Trim().ToLowerInvariant();
        return $"{adapterId.ToLowerInvariant()}|{normWs}|{model}";
    }

    public async Task<AdapterRunResult> RunTurnAsync(
        string adapterId,
        string protocol,
        string exePath,
        string[] baseAcpArgs,
        bool modelViaFlag,
        bool modelViaConfig,
        bool setTraeModelOption,
        AdapterTaskRequest request,
        Func<EventEnvelope, Task> onEvent,
        Func<JsonElement, string> extractUpdateText,
        Func<JsonElement, string, string> extractErrorMessage,
        CancellationToken ct = default)
    {
        if (_disposed)
            return new AdapterRunResult(false, null, null, "会话池已关闭", "pool_disposed");

        var key = BuildKey(adapterId, request.WorkspacePath, request.ModelName);

        // Allow at most 1 transparent respawn if a previously warm session had exited cleanly before this turn
        for (int attempt = 0; attempt < 2; attempt++)
        {
            PooledAcpSession session;
            lock (_createGate)
            {
                if (!_sessions.TryGetValue(key, out session!) || session.IsDead)
                {
                    if (session is not null) EvictAndDispose(key, session);
                    session = new PooledAcpSession(
                        adapterId, protocol, exePath, baseAcpArgs, modelViaFlag, modelViaConfig, setTraeModelOption,
                        request.WorkspacePath, request.ModelName);
                    _sessions[key] = session;
                }
            }

            if (session.IsDead)
            {
                EvictAndDispose(key, session);
                continue;
            }

            await session.TurnGate.WaitAsync(ct);
            try
            {
                if (session.IsDead)
                {
                    EvictAndDispose(key, session);
                    continue;
                }

                var wasWarm = session.Initialized;
                if (!session.Initialized)
                {
                    var initErr = await session.InitializeAndCreateSessionAsync(ct);
                    if (initErr is not null)
                    {
                        EvictAndDispose(key, session);
                        if (attempt == 0 && !IsAuthError(initErr)) continue;
                        return new AdapterRunResult(false, null, null, initErr, IsAuthError(initErr) ? "auth_required" : "init_failed");
                    }
                }

                await onEvent(new EventEnvelope(
                    $"evt-{Guid.NewGuid().ToString("N")[..10]}", adapterId, protocol, "1",
                    request.ProjectId, request.AgentId, session.SessionId, request.RunId, request.TaskId,
                    DateTimeOffset.UtcNow, 0, EventKind.Started, "{}",
                    wasWarm ? $"复用长驻 ACP 会话 {session.SessionId} (PID {session.ProcessId}, 第 {session.TurnCount + 1} 轮)" : $"已建立长驻 ACP 会话 {session.SessionId} (PID {session.ProcessId})",
                    adapterId));

                var res = await session.SendPromptAsync(request, onEvent, extractUpdateText, extractErrorMessage, ct);
                if (!res.Succeeded)
                {
                    // Evict immediately on auth errors, pending approval frames, crashes, or broken stream so next turn starts fresh!
                    if (IsAuthError(res.Summary) || res.Error is "stream_closed" or "cancelled_killed" or "acp_fatal" or "approval_required")
                    {
                        EvictAndDispose(key, session);
                    }
                }
                return res;
            }
            finally
            {
                try { session.TurnGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        return new AdapterRunResult(false, null, null, "无法建立长驻 ACP 会话", "spawn_failed");
    }

    public int EvictIdle(TimeSpan maxIdle)
    {
        var cutoff = DateTimeOffset.UtcNow - maxIdle;
        int removed = 0;
        foreach (var kv in _sessions.ToArray())
        {
            if (kv.Value.IsDead)
            {
                if (EvictAndDispose(kv.Key, kv.Value)) removed++;
                continue;
            }
            if (kv.Value.LastUsedAtUtc < cutoff && kv.Value.TurnGate.Wait(0))
            {
                try
                {
                    if (EvictAndDispose(kv.Key, kv.Value)) removed++;
                }
                finally
                {
                    try { kv.Value.TurnGate.Release(); } catch { }
                }
            }
        }
        return removed;
    }

    public void EvictAdapter(string adapterId)
    {
        foreach (var kv in _sessions.ToArray())
        {
            if (string.Equals(kv.Value.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase))
                EvictAndDispose(kv.Key, kv.Value);
        }
    }

    private bool EvictAndDispose(string key, PooledAcpSession session)
    {
        if (_sessions.TryRemove(new KeyValuePair<string, PooledAcpSession>(key, session)))
        {
            session.Dispose();
            return true;
        }
        return false;
    }

    private static bool IsAuthError(string? text) =>
        !string.IsNullOrEmpty(text) && (
            text.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Authentication required", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Authentication Fails", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("未登录", StringComparison.Ordinal));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _sessions.ToArray())
        {
            if (_sessions.TryRemove(kv.Key, out var s)) s.Dispose();
        }
    }

    private sealed class PooledAcpSession : IDisposable
    {
        public string AdapterId { get; }
        public string Protocol { get; }
        public string WorkspacePath { get; }
        public string ModelKey { get; }
        public string? ModelName { get; }
        public string SessionId { get; private set; } = "";
        public int ProcessId => _proc?.Id ?? 0;
        public int TurnCount { get; private set; }
        public bool Initialized { get; private set; }
        public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastUsedAtUtc { get; private set; } = DateTimeOffset.UtcNow;
        public SemaphoreSlim TurnGate { get; } = new(1, 1);
        public bool IsDead => _disposed || _proc is null || _proc.HasExited;

        private readonly string _exePath;
        private readonly string[] _baseArgs;
        private readonly bool _modelViaFlag;
        private readonly bool _modelViaConfig;
        private readonly bool _setTraeModelOption;
        private Process? _proc;
        private int _nextRpcId = 10;
        private readonly Queue<string> _stderrTail = new();
        private readonly object _stderrGate = new();
        private bool _disposed;

        public PooledAcpSession(
            string adapterId, string protocol, string exePath, string[] baseArgs,
            bool modelViaFlag, bool modelViaConfig, bool setTraeModelOption,
            string workspacePath, string? modelName)
        {
            AdapterId = adapterId;
            Protocol = protocol;
            _exePath = exePath;
            _baseArgs = baseArgs;
            _modelViaFlag = modelViaFlag;
            _modelViaConfig = modelViaConfig;
            _setTraeModelOption = setTraeModelOption;
            WorkspacePath = string.IsNullOrWhiteSpace(workspacePath) ? Environment.CurrentDirectory : Path.GetFullPath(workspacePath);
            ModelName = string.IsNullOrWhiteSpace(modelName) || modelName == "default" ? null : modelName.Trim();
            ModelKey = ModelName ?? "default";
            SpawnProcess();
        }

        private void SpawnProcess()
        {
            var launchArgs = new List<string>(_baseArgs);
            if (!string.IsNullOrEmpty(ModelName) && IsSafeModelSlug(ModelName))
            {
                if (_modelViaFlag) { launchArgs.Add("--model"); launchArgs.Add(ModelName); }
                else if (_modelViaConfig) { launchArgs.Add("-c"); launchArgs.Add($"model=\"{ModelName}\""); }
            }

            var isCmd = _exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || _exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = isCmd
                ? SafeProcessLauncher.CreateTrustedCmdScript(_exePath, launchArgs, WorkspacePath)
                : SafeProcessLauncher.CreateDirect(_exePath, launchArgs, WorkspacePath);

            _proc = Process.Start(psi);
            if (_proc is null) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    string? errLine;
                    while ((errLine = await _proc.StandardError.ReadLineAsync()) is not null)
                    {
                        if (string.IsNullOrWhiteSpace(errLine)) continue;
                        lock (_stderrGate)
                        {
                            _stderrTail.Enqueue(PathSecurity.RedactSecrets(errLine));
                            while (_stderrTail.Count > 8) _stderrTail.Dequeue();
                        }
                    }
                }
                catch { }
            });
        }

        public async Task<string?> InitializeAndCreateSessionAsync(CancellationToken ct)
        {
            if (_proc is null || _proc.HasExited) return "无法启动 ACP 子进程";
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initCts.CancelAfter(TimeSpan.FromSeconds(15));

            try
            {
                await SendJsonAsync(new
                {
                    jsonrpc = "2.0", id = 1, method = "initialize",
                    @params = new { protocolVersion = 1, clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }, clientInfo = new { name = "synapse", version = "0.6.0" } }
                }, initCts.Token);

                while (!initCts.IsCancellationRequested)
                {
                    var line = await _proc.StandardOutput.ReadLineAsync(initCts.Token);
                    if (line is null) return "ACP 初始化期间流关闭" + GetStderrSummary();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out var errObj))
                        return ExtractErr(errObj, line);

                    if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    {
                        var id = idEl.GetInt32();
                        if (id == 1 && root.TryGetProperty("result", out _))
                        {
                            await SendJsonAsync(new
                            {
                                jsonrpc = "2.0", id = 2, method = "session/new",
                                @params = new { cwd = WorkspacePath, mcpServers = Array.Empty<object>() }
                            }, initCts.Token);
                        }
                        else if (id == 2 && root.TryGetProperty("result", out var res) && res.TryGetProperty("sessionId", out var sidEl))
                        {
                            SessionId = sidEl.GetString() ?? "";
                            if (_setTraeModelOption && !string.IsNullOrEmpty(ModelName) && IsSafeConfigModelValue(ModelName))
                            {
                                await SendJsonAsync(new
                                {
                                    jsonrpc = "2.0", id = 3, method = "session/set_config_option",
                                    @params = new { sessionId = SessionId, configId = "model", value = ModelName }
                                }, initCts.Token);
                            }
                            Initialized = true;
                            LastUsedAtUtc = DateTimeOffset.UtcNow;
                            return null;
                        }
                    }
                }
                return "ACP 初始化超时" + GetStderrSummary();
            }
            catch (Exception ex)
            {
                return PathSecurity.RedactSecrets(ex.Message) + GetStderrSummary();
            }
        }

        public async Task<AdapterRunResult> SendPromptAsync(
            AdapterTaskRequest request,
            Func<EventEnvelope, Task> onEvent,
            Func<JsonElement, string> extractUpdateText,
            Func<JsonElement, string, string> extractErrorMessage,
            CancellationToken ct)
        {
            if (_proc is null || _proc.HasExited)
                return new AdapterRunResult(false, _proc?.ExitCode, SessionId, "长驻进程已退出" + GetStderrSummary(), "stream_closed");

            var rpcId = Interlocked.Increment(ref _nextRpcId);
            LastUsedAtUtc = DateTimeOffset.UtcNow;

            using var reg = ct.Register(() =>
            {
                try
                {
                    var cancelMsg = JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "session/cancel",
                        @params = new { sessionId = SessionId }
                    });
                    _proc.StandardInput.WriteLine(cancelMsg);
                    _proc.StandardInput.Flush();
                }
                catch { }
            });

            try
            {
                await SendJsonAsync(new
                {
                    jsonrpc = "2.0",
                    id = rpcId,
                    method = "session/prompt",
                    @params = new { sessionId = SessionId, prompt = new[] { new { type = "text", text = request.Prompt } } }
                }, ct);

                while (!ct.IsCancellationRequested)
                {
                    var line = await _proc.StandardOutput.ReadLineAsync(ct);
                    if (line is null)
                        return new AdapterRunResult(false, _proc.HasExited ? _proc.ExitCode : null, SessionId, "ACP 流意外结束" + GetStderrSummary(), "stream_closed");
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == rpcId)
                    {
                        LastUsedAtUtc = DateTimeOffset.UtcNow;
                        TurnCount++;
                        if (root.TryGetProperty("error", out var errObj))
                        {
                            var msg = extractErrorMessage(errObj, line);
                            await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                                request.ProjectId, request.AgentId, SessionId, request.RunId, request.TaskId,
                                DateTimeOffset.UtcNow, 0, EventKind.Failure, line, msg, AdapterId));
                            return new AdapterRunResult(false, null, SessionId, msg, "acp_error");
                        }
                        var outcome = ProtocolActivity.AcpEnd(root, SessionId);
                        await onEvent(new EventEnvelope($"evt-{Guid.NewGuid():N}", AdapterId, Protocol, "1",
                            request.ProjectId, request.AgentId, SessionId, request.RunId, request.TaskId,
                            DateTimeOffset.UtcNow, 0, outcome.Succeeded ? EventKind.Finished : EventKind.Failure,
                            "{}", outcome.Summary, AdapterId));
                        return outcome;
                    }

                    if (root.TryGetProperty("method", out var mEl))
                    {
                        var method = mEl.GetString() ?? "";
                        if (method == "session/request_permission")
                        {
                            await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                                request.ProjectId, request.AgentId, SessionId, request.RunId, request.TaskId,
                                DateTimeOffset.UtcNow, 0, EventKind.PermissionRequest, "{}", "ACP 请求人工审批", AdapterId));
                            return new AdapterRunResult(false, null, SessionId, "等待人工审批", "approval_required");
                        }
                        if (method == "session/update")
                        {
                            if (ProtocolActivity.Tool(root) is { } tool)
                            {
                                await onEvent(new EventEnvelope($"evt-{Guid.NewGuid():N}", AdapterId, Protocol, "1",
                                    request.ProjectId, request.AgentId, SessionId, request.RunId, request.TaskId,
                                    DateTimeOffset.UtcNow, 0, tool.Kind, "{}", tool.Summary, AdapterId));
                                continue;
                            }
                            var delta = extractUpdateText(root);
                            if (!string.IsNullOrEmpty(delta))
                            {
                                await onEvent(new EventEnvelope($"evt-{Guid.NewGuid().ToString("N")[..10]}", AdapterId, Protocol, "1",
                                    request.ProjectId, request.AgentId, SessionId, request.RunId, request.TaskId,
                                    DateTimeOffset.UtcNow, 0, EventKind.MessageDelta, line, delta, AdapterId));
                            }
                        }
                    }
                }
                return new AdapterRunResult(false, null, SessionId, "已取消 ACP 运行（已发送 session/cancel）", "cancelled_killed");
            }
            catch (OperationCanceledException)
            {
                return new AdapterRunResult(false, null, SessionId, "已取消 ACP 运行（已发送 session/cancel）", "cancelled_killed");
            }
            catch (Exception ex)
            {
                return new AdapterRunResult(false, null, SessionId, PathSecurity.RedactSecrets(ex.Message) + GetStderrSummary(), "acp_fatal");
            }
        }

        private async Task SendJsonAsync(object payload, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(payload);
            await _proc!.StandardInput.WriteLineAsync(json.AsMemory(), ct);
            await _proc.StandardInput.FlushAsync(ct);
        }

        private string GetStderrSummary()
        {
            lock (_stderrGate) return _stderrTail.Count == 0 ? "" : " | stderr: " + string.Join(" / ", _stderrTail);
        }

        private static string ExtractErr(JsonElement errObj, string fallback)
        {
            if (errObj.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("message", out var dm) && dm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dm.GetString()))
                return dm.GetString()!;
            if (errObj.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
                return em.GetString()!;
            return fallback;
        }

        private static bool IsSafeModelSlug(string slug) =>
            slug.Length <= 80 && slug.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/');

        private static bool IsSafeConfigModelValue(string val) =>
            val.Length <= 120 && val.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/' or '[' or ']' or '"' or ',');

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SafeProcessLauncher.KillProcessTreeSafe(_proc);
            _proc?.Dispose();
        }
    }
}
