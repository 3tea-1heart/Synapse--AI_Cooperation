using System.Text;
using System.Text.Json;
using Synapse.Core;

namespace Synapse.Bridge;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                Synapse.Bridge v0.5.0 — 本地有鉴权 MCP Server / CLI 桥接器

                用法:
                  Synapse.Bridge mcp --token <token> [--data-root <dir>]
                  Synapse.Bridge status [--data-root <dir>]
                  Synapse.Bridge post --token <token> --project <id> --channel <ch> --text <msg> [--data-root <dir>]
                  Synapse.Bridge inbox --token <token> --project <id> [--data-root <dir>]
                """);
            return 0;
        }

        var mode = args[0].ToLowerInvariant();
        var dataRoot = GetArg(args, "--data-root");
        // S01 fix: Bridge MUST NEVER act as coordinator or run startup crash recovery!
        using var service = new SynapseService(dataRoot, isCoordinatorOwner: false);

        try
        {
            switch (mode)
            {
                case "mcp":
                {
                    var token = GetArg(args, "--token") ?? Environment.GetEnvironmentVariable("SYNAPSE_TOKEN") ?? "";
                    var server = new McpServer(service, token);
                    string? line;
                    while ((line = await Console.In.ReadLineAsync()) is not null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var response = server.HandleJsonRpcLine(line);
                        if (!string.IsNullOrEmpty(response))
                        {
                            await Console.Out.WriteLineAsync(response);
                            await Console.Out.FlushAsync();
                        }
                    }
                    return 0;
                }
                case "status":
                {
                    var snapshot = new
                    {
                        emergencyStop = service.Settings.EmergencyStopActive,
                        dispatchPaused = service.Settings.DispatchPaused,
                        projects = service.Store.ListProjects().Count,
                        tasks = service.Store.ListTasks().Count,
                        pendingDecisions = service.Store.ListDecisions(status: DecisionStatus.Pending).Count
                    };
                    Console.WriteLine(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
                    return 0;
                }
                case "post":
                {
                    var token = service.AuthenticateToken(GetArg(args, "--token") ?? Environment.GetEnvironmentVariable("SYNAPSE_TOKEN") ?? "", requiredScope: "message:write");
                    var pid = GetArg(args, "--project") ?? token.ProjectId;
                    if (token.ProjectId != "*" && !string.Equals(token.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("跨项目发帖被拒绝");
                    var res = service.PostMessage(pid, GetArg(args, "--channel") ?? "discussion", token.AgentId, GetArg(args, "--text") ?? "", source: "cli");
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        sent = res.Sent,
                        note = res.Note,
                        messageId = res.Message?.MessageId,
                        channel = res.Message?.Channel,
                        senderId = res.Message?.SenderId,
                        createdAtUtc = res.Message?.CreatedAtUtc
                    }));
                    return res.Sent ? 0 : 2;
                }
                case "inbox":
                {
                    var token = service.AuthenticateToken(GetArg(args, "--token") ?? Environment.GetEnvironmentVariable("SYNAPSE_TOKEN") ?? "");
                    var pid = GetArg(args, "--project") ?? token.ProjectId;
                    if (token.ProjectId != "*" && !string.Equals(token.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("跨项目读取被拒绝");
                    var msgs = service.ReadInbox(pid, token.AgentId);
                    Console.WriteLine(JsonSerializer.Serialize(msgs.Select(m => new { m.Seq, m.Message.Channel, m.Message.SenderId, m.Message.Body, m.Message.CreatedAtUtc })));
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"未知子命令: {mode}");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(PathSecurity.RedactSecrets(ex.Message));
            return 1;
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}
