using System.Text.Json;
using Synapse.Core;

namespace Synapse.Adapters;

/// <summary>Translate only public lifecycle metadata. Tool payloads, inputs,
/// command lines, raw results and private reasoning never enter these events.</summary>
public static class ProtocolActivity
{
    private static JsonElement Field(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var v) ? v : default;
    private static string? Text(JsonElement parent, string key) =>
        Field(parent, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static (EventKind Kind, string Summary)? Tool(JsonElement root)
    {
        var p = Field(root, "params");
        var method = Text(root, "method");
        if (method == "session/update")
        {
            var update = Field(p, "update");
            var phase = Text(update, "sessionUpdate");
            if (phase is not ("tool_call" or "tool_call_update")) return null;
            var name = Text(update, "kind") switch
            {
                "read" => "读取文件", "edit" => "编辑文件", "search" => "搜索",
                "execute" => "执行命令", "fetch" => "获取内容", _ => "工具调用"
            };
            return Text(update, "status") switch
            {
                "failed" => (EventKind.ToolResult, name + "失败"),
                "completed" => (EventKind.ToolResult, name + "完成"),
                "pending" => (EventKind.ToolStarted, name + "待执行"),
                "in_progress" => (EventKind.ToolStarted, name + "进行中"),
                _ => (EventKind.ToolStarted, name + (phase == "tool_call" ? "已登记" : "有更新"))
            };
        }
        if (method is not ("item/started" or "item/completed")) return null;
        var item = Field(p, "item");
        var label = Text(item, "type") switch
        {
            "commandExecution" => "执行命令",
            "fileChange" => "修改文件",
            "mcpToolCall" => "MCP 工具",
            "dynamicToolCall" => "工具调用",
            "webSearch" => "网页搜索",
            _ => null
        };
        if (label is null) return null;
        if (method == "item/started") return (EventKind.ToolStarted, label + "开始");
        var status = Text(item, "status");
        var failed = status is "failed" or "declined" ||
            (Field(item, "exitCode") is { ValueKind: JsonValueKind.Number } code &&
             code.TryGetInt32(out var value) && value != 0);
        return (EventKind.ToolResult, label + (failed ? "未成功" : "结束"));
    }

    public static AdapterRunResult CodexEnd(JsonElement root, string? threadId, string? turnId)
    {
        var p = Field(root, "params");
        var turn = Field(p, "turn");
        if (string.IsNullOrEmpty(turnId) || Text(turn, "id") != turnId || Text(p, "threadId") != threadId)
            return new(false, null, threadId, "无法确认本轮 Codex 结果", "unexpected_turn");
        var message = Text(Field(turn, "error"), "message");
        return Text(turn, "status") switch
        {
            "completed" => new(true, 0, threadId, "Codex 已完成", null),
            "interrupted" => new(false, null, threadId, "Codex 已中断", "cancelled"),
            "failed" => new(false, null, threadId, PathSecurity.RedactSecrets(message ?? "Codex 运行失败"), "turn_failed"),
            _ => new(false, null, threadId, "Codex 未返回有效结束状态", "unknown_status")
        };
    }

    public static AdapterRunResult AcpEnd(JsonElement root, string? sessionId) =>
        Text(Field(root, "result"), "stopReason") switch
        {
            "end_turn" => new(true, 0, sessionId, "ACP 本轮已结束", null),
            "cancelled" => new(false, null, sessionId, "ACP 已取消", "cancelled"),
            "max_tokens" or "max_turn_requests" => new(false, null, sessionId, "ACP 已到本轮上限", "limit"),
            "refusal" => new(false, null, sessionId, "ACP 拒绝了本次请求", "refusal"),
            _ => new(false, null, sessionId, "无法确认 ACP 结束原因", "unknown_status")
        };
}
