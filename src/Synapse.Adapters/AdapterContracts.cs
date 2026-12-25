using System.Diagnostics;
using System.Text;
using Synapse.Core;

namespace Synapse.Adapters;

public interface IHarnessAdapter
{
    string AdapterId { get; }
    string DisplayName { get; }
    string HarnessId { get; }
    string Protocol { get; }
    bool IsDemo { get; }

    Task<AdapterDiscovery> ProbeAsync(string? executableOverride, CancellationToken ct = default);
    Task<(ProviderAccount? Account, IReadOnlyList<QuotaSnapshot> Quotas)> ReadQuotaSnapshotAsync(string? executableOverride, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListModelsAsync(string? executableOverride, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<AdapterRunResult> RunTaskAsync(AdapterTaskRequest request, Func<EventEnvelope, Task> onEvent, CancellationToken ct = default);
}

public sealed record AdapterTaskRequest(
    string ProjectId,
    string TaskId,
    string RunId,
    string AgentId,
    string WorkspacePath,
    string Prompt,
    string? ExecutableOverride,
    string? SessionId = null,
    string? ModelName = null,
    bool ReadOnlySandbox = true,
    string? ReasoningEffort = null);

public sealed record AdapterRunResult(
    bool Succeeded,
    int? ExitCode,
    string? SessionId,
    string Summary,
    string? Error);

public static class SafeProcessLauncher
{
    public static ProcessStartInfo CreateDirect(string exePath, IEnumerable<string> args, string? workingDir = null)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
            psi.WorkingDirectory = workingDir;
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static ProcessStartInfo CreateTrustedCmdScript(string cmdScriptPath, IEnumerable<string> fixedFlags, string? workingDir = null)
    {
        // Never pass user prompts on cmd.exe command line! Only trusted executable path + fixed literal flags.
        var fullCmd = Path.GetFullPath(cmdScriptPath);
        if (!File.Exists(fullCmd)) throw new FileNotFoundException($"找不到官方命令脚本: {fullCmd}");
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
            psi.WorkingDirectory = workingDir;

        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/s");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(fullCmd);
        foreach (var f in fixedFlags) psi.ArgumentList.Add(f);
        return psi;
    }

    public static void KillProcessTreeSafe(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may already have exited
        }
    }

    public static string? FindOnPath(params string[] executableNames)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            foreach (var name in executableNames)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }
}

public sealed class AdapterRegistry
{
    private readonly Dictionary<string, IHarnessAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);
    public AcpSessionPool SessionPool { get; } = new();

    public void Register(IHarnessAdapter adapter) => _adapters[adapter.AdapterId] = adapter;

    public IHarnessAdapter? Get(string adapterId) =>
        _adapters.TryGetValue(adapterId, out var a) ? a : null;

    public IReadOnlyList<IHarnessAdapter> ListAll(bool includeDemo = true) =>
        _adapters.Values.Where(a => includeDemo || !a.IsDemo).ToList();

    public void DisposePools() => SessionPool.Dispose();

    public static AdapterRegistry CreateDefault()
    {
        var reg = new AdapterRegistry();
        reg.Register(new CodexRpcAdapter());
        reg.Register(AcpGenericAdapter.CreateDsh().WithPool(reg.SessionPool));
        reg.Register(AcpGenericAdapter.CreateWorkBuddyCode().WithPool(reg.SessionPool));
        reg.Register(AcpGenericAdapter.CreateTraeCli().WithPool(reg.SessionPool));
        reg.Register(AcpGenericAdapter.CreateAntigravityCli().WithPool(reg.SessionPool));
        reg.Register(AcpGenericAdapter.CreateOpenCode().WithPool(reg.SessionPool));
        reg.Register(ManualMcpAdapter.CreateDoubao());
        reg.Register(new MockAdapter());
        return reg;
    }
}
