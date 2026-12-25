using System.Text.RegularExpressions;

namespace Synapse.Core;

public enum FeedbackKind
{
    Suggestion,
    Risk,
    Collaboration,
    General
}

public sealed record ExtractedFeedback(
    string ReplyId,
    int Index,
    FeedbackKind Kind,
    string Summary,
    string IdempotencyKey);

/// <summary>
/// Extracts actionable feedback items (【建议】/【风险】/【需协作】/numbered items) from AI replies
/// so Synapse turns passive chat into a two-way task & handoff workflow.
/// </summary>
public static partial class FeedbackExtractor
{
    public static List<ExtractedFeedback> Extract(string replyId, string? text)
    {
        var results = new List<ExtractedFeedback>();
        if (string.IsNullOrWhiteSpace(text)) return results;

        int idx = 0;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 6) continue;

            FeedbackKind? kind = null;
            if (line.Contains("【风险】", StringComparison.Ordinal) || line.Contains("风险：", StringComparison.Ordinal) || line.Contains("警惕", StringComparison.Ordinal))
                kind = FeedbackKind.Risk;
            else if (line.Contains("【需协作】", StringComparison.Ordinal) || line.Contains("交接", StringComparison.Ordinal) || line.Contains("复核", StringComparison.Ordinal))
                kind = FeedbackKind.Collaboration;
            else if (line.Contains("【建议】", StringComparison.Ordinal) || line.Contains("建议：", StringComparison.Ordinal) || NumberedItemRegex().IsMatch(line))
                kind = FeedbackKind.Suggestion;

            if (kind is null) continue;
            var clean = StripMarkdownLight(line);
            if (clean.Length > 140) clean = clean[..140] + "…";
            var key = PathSecurity.ComputeTextSha256($"{replyId}|{idx}|{clean}");
            results.Add(new ExtractedFeedback(replyId, idx++, kind.Value, clean, key));
            if (results.Count >= 6) break;
        }
        return results;
    }

    public static string TranslateChannelToHumanZh(string channel, string senderId) => channel.ToLowerInvariant() switch
    {
        "review" => $"{ShortAgentName(senderId)} 提交了评审意见",
        "handoff" => $"{ShortAgentName(senderId)} 发起了任务交接",
        "decisions" => $"{ShortAgentName(senderId)} 记录了决策提案",
        "cockpit" => $"{ShortAgentName(senderId)} 在工作台回复",
        _ => $"{ShortAgentName(senderId)} 在讨论区发言"
    };

    public static string ShortAgentName(string id) => id.ToLowerInvariant() switch
    {
        "agent-codex" => "Codex",
        "agent-workbuddy" => "WorkBuddy",
        "agent-dsh" => "DSH",
        "agent-trae" => "TRAE",
        "agent-doubao" => "豆包",
        "demo-worker" => "演示工程师",
        "demo-reviewer" => "演示审查员",
        _ => id
    };

    public static string StripMarkdownLight(string text)
    {
        var s = text.Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal);
        return LeadingBulletRegex().Replace(s, "").Trim();
    }

    [GeneratedRegex(@"^(\d+[\.\)、]|[-*•])\s+")]
    private static partial Regex NumberedItemRegex();

    [GeneratedRegex(@"^([#>\-*•]+|\d+[\.\)、])\s*")]
    private static partial Regex LeadingBulletRegex();
}
