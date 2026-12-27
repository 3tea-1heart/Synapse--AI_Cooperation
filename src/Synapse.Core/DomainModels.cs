using System.Text.Json.Serialization;

namespace Synapse.Core;

public enum ConnectionState
{
    NotInstalled,
    NotConnected,
    InstalledNotLoggedIn,
    Connected,
    Disconnected,
    UnsupportedInterface,
    ProcessDetectedUnknown,
    Unknown
}

public enum WorkState
{
    Idle,
    Queued,
    Running,
    WaitingApproval,
    WaitingExternalModel,
    WaitingQuota,
    Blocked,
    Interrupting,
    Uncertain
}

public enum TaskState
{
    Draft,
    Ready,
    Queued,
    Claimed,
    Running,
    WaitingInput,
    WaitingBudget,
    Blocked,
    Submitted,
    Reviewing,
    ChangesRequested,
    Accepted,
    MergePending,
    Merged,
    Published,
    Cancelled,
    Failed,
    InterruptedUnknown,
    Superseded
}

public enum QuotaKind
{
    Percentage,
    TimeWindow,
    Credits,
    Tokens,
    Currency,
    Calls
}

public enum QuotaSource
{
    OfficialApi,
    ObservedUsage,
    Manual,
    Estimated,
    Unknown
}

public enum EventKind
{
    Started,
    MessageDelta,
    ToolStarted,
    ToolResult,
    Progress,
    Usage,
    PermissionRequest,
    UserInput,
    Failure,
    Artifact,
    Submitted,
    Finished,
    Heartbeat,
    MessageSnapshot
}

public enum DecisionCategory
{
    Permission,
    ProductDecision,
    BudgetApproval,
    MergeApproval,
    TaskAcceptance,
    BlockerResolution
}

public enum DecisionStatus
{
    Pending,
    Approved,
    Rejected,
    Expired
}

public enum WorkspaceStrategy
{
    GitWorktree,
    IsolatedSnapshot,
    CopyAllowedFiles,
    ReadOnlyReference
}

[Flags]
public enum AdapterCapabilities
{
    None = 0,
    Discover = 1 << 0,
    SessionList = 1 << 1,
    Start = 1 << 2,
    Send = 1 << 3,
    Stream = 1 << 4,
    Resume = 1 << 5,
    Cancel = 1 << 6,
    Approvals = 1 << 7,
    Mcp = 1 << 8,
    QuotaRead = 1 << 9,
    UsageEvents = 1 << 10,
    ExternalObserve = 1 << 11,
    AttachExisting = 1 << 12
}

public sealed record AdapterDiscovery(
    string AdapterId,
    string DisplayName,
    string Protocol,
    string? ExecutablePath,
    string? Version,
    ConnectionState ConnectionState,
    AdapterCapabilities Capabilities,
    string Evidence,
    string? BlockerReason,
    DateTimeOffset ProbedAtUtc,
    bool IsDemo = false);

public sealed record ProviderAccount(
    string AccountId,
    string Alias,
    string Provider,
    string? PlanType,
    string AuthStatus,
    DateTimeOffset UpdatedAtUtc,
    bool IsDemo = false);

public sealed record QuotaSnapshot(
    string Id,
    string AccountId,
    string Provider,
    string? Model,
    string LimitId,
    QuotaKind Kind,
    string Unit,
    double? Limit,
    double? Used,
    double? Remaining,
    bool IsRemainingDerived,
    DateTimeOffset? ResetAtUtc,
    DateTimeOffset AsOfUtc,
    QuotaSource Source,
    string Confidence,
    string? Note = null,
    bool IsDemo = false);

public sealed record AgentInstance(
    string AgentId,
    string DisplayName,
    string HarnessId,
    string AdapterId,
    string Role,
    string? ModelName,
    string? AccountId,
    string? ExecutableOverride,
    ConnectionState ConnectionState,
    WorkState WorkState,
    string? CurrentProjectId,
    string? CurrentTaskId,
    string? CurrentSessionId,
    string? CurrentWorkspacePath,
    DateTimeOffset? LastEventAtUtc,
    string? StatusDetail,
    AdapterCapabilities Capabilities,
    bool Enabled,
    bool IsManagedSession,
    bool IsDemo = false);

public sealed record ProjectRecord(
    string ProjectId,
    string Name,
    string RootPath,
    bool IsGitRepo,
    string? HeadSha,
    string? Branch,
    bool IsDirty,
    string? GitStatusSummary,
    string? DocsPath,
    string? PhaseGoal,
    string DangerRules,
    int MaxConcurrency,
    string? LeadAgentId,
    string? ReviewerAgentId,
    bool AutoDispatchEnabled,
    int AutoDispatchDailyCap,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool IsDemo = false);

public sealed record TaskRecord(
    string TaskId,
    string ProjectId,
    string Title,
    string Goal,
    string Rationale,
    string ScopeFilesJson,
    string ForbiddenActions,
    string DependenciesJson,
    int Priority,
    string Role,
    string? AllowedAdapter,
    string? AssignedAgentId,
    string? ReviewerAgentId,
    string? BaseCommitOrSnapshot,
    WorkspaceStrategy WorkspaceStrategy,
    string? WorkspacePath,
    string ExpectedArtifactsJson,
    string AcceptanceCriteria,
    double? BudgetCap,
    string BudgetUnit,
    int MaxRuntimeSeconds,
    int MaxTurns,
    TaskState State,
    string? StateReason,
    int Version,
    string? ClaimedByAgentId,
    DateTimeOffset? LeaseExpiresAtUtc,
    int AutoReworkCount,
    string? DispatchRationale,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool IsDemo = false);

public sealed record RunRecord(
    string RunId,
    string TaskId,
    string ProjectId,
    string AgentId,
    string AdapterId,
    string? SessionId,
    string IdempotencyKey,
    int Attempt,
    string? ActualModel,
    string Status,
    string? Summary,
    int? ExitCode,
    int? ProcessId,
    string? WorkspacePath,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    DateTimeOffset? LastHeartbeatUtc,
    bool IsDemo = false);

public sealed record MessageRecord(
    string MessageId,
    string ProjectId,
    string Channel,
    string SenderId,
    string? RecipientId,
    string? TaskId,
    string? ReplyToMessageId,
    string Body,
    string MentionsJson,
    string ArtifactRefsJson,
    string Source,
    string CauseEventId,
    int HopCount,
    string ContentHash,
    DateTimeOffset CreatedAtUtc,
    bool IsDemo = false);

public sealed record EventEnvelope(
    string EventId,
    string SourceAdapter,
    string Protocol,
    string? ProtocolVersion,
    string? ProjectId,
    string? AgentId,
    string? SessionId,
    string? RunId,
    string? TaskId,
    DateTimeOffset TsUtc,
    long Sequence,
    EventKind Kind,
    string PayloadJson,
    string Summary,
    string? SourceEvidence,
    bool IsDemo = false);

public sealed record DecisionRecord(
    string DecisionId,
    string ProjectId,
    string? TaskId,
    string? AgentId,
    DecisionCategory Category,
    string Title,
    string Detail,
    string OptionsJson,
    string? RecommendedOption,
    string? ActionTarget,
    string? ActionName,
    DecisionStatus Status,
    string? DecidedBy,
    string? ResolutionNote,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? DecidedAtUtc,
    bool IsDemo = false);

public sealed record ArtifactRecord(
    string ArtifactId,
    string ProjectId,
    string TaskId,
    string? RunId,
    string RelativePath,
    string Sha256,
    string Kind,
    long SizeBytes,
    string CreatedBy,
    DateTimeOffset CreatedAtUtc,
    bool IsDemo = false);

public sealed record TaskProposal(
    string ProposalId,
    string ProjectId,
    string ProposedByAgentId,
    string ProposalType,
    string? TargetTaskId,
    string? SuggestedAgentId,
    string Title,
    string PayloadJson,
    string Status,
    DateTimeOffset CreatedAtUtc);

public sealed record KnowledgeEntry(
    string EntryId,
    string ProjectId,
    string Category,
    string Title,
    string Content,
    string SourceRef,
    string RecordedBy,
    DateTimeOffset CreatedAtUtc);

public sealed record AgentToken(
    string TokenId,
    string TokenHash,
    string AgentId,
    string ProjectId,
    string Scopes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    bool Revoked);

public sealed record DispatchSuggestion(
    string TaskId,
    string TaskTitle,
    string? RecommendedAgentId,
    string? RecommendedAgentName,
    bool CanAutoDispatch,
    string Rationale,
    string? BlockReason);

public sealed record GitInspection(
    bool Exists,
    bool IsGitRepo,
    string? HeadSha,
    string? Branch,
    bool IsDirty,
    int WorktreeCount,
    string StatusSummary,
    string? Error);

public sealed record SynapseSettings(
    bool EmergencyStopActive,
    bool DispatchPaused,
    bool DemoModeEnabled,
    string ManagedDataRoot,
    string ManagedWorkspacesRoot,
    int MaxCrossAgentHops,
    int MaxAutoReworkCount,
    int MentionCoalesceSeconds,
    Dictionary<string, string> AdapterPathOverrides);

public static class TaskStateMachine
{
    private static readonly Dictionary<TaskState, HashSet<TaskState>> Allowed = new()
    {
        [TaskState.Draft] = new() { TaskState.Ready, TaskState.Cancelled, TaskState.Superseded },
        [TaskState.Ready] = new() { TaskState.Queued, TaskState.WaitingBudget, TaskState.Blocked, TaskState.Cancelled, TaskState.Superseded },
        [TaskState.Queued] = new() { TaskState.Claimed, TaskState.WaitingBudget, TaskState.Blocked, TaskState.Cancelled, TaskState.Superseded },
        [TaskState.Claimed] = new() { TaskState.Running, TaskState.Queued, TaskState.WaitingInput, TaskState.WaitingBudget, TaskState.Blocked, TaskState.InterruptedUnknown, TaskState.Cancelled },
        [TaskState.Running] = new() { TaskState.Submitted, TaskState.WaitingInput, TaskState.WaitingBudget, TaskState.Blocked, TaskState.Failed, TaskState.InterruptedUnknown, TaskState.Cancelled },
        [TaskState.WaitingInput] = new() { TaskState.Running, TaskState.Queued, TaskState.Blocked, TaskState.Cancelled },
        [TaskState.WaitingBudget] = new() { TaskState.Ready, TaskState.Queued, TaskState.Running, TaskState.Blocked, TaskState.Cancelled },
        [TaskState.Blocked] = new() { TaskState.Ready, TaskState.Queued, TaskState.Running, TaskState.Failed, TaskState.Cancelled },
        [TaskState.Submitted] = new() { TaskState.Reviewing, TaskState.ChangesRequested, TaskState.Accepted, TaskState.Cancelled },
        [TaskState.Reviewing] = new() { TaskState.Accepted, TaskState.ChangesRequested, TaskState.Blocked, TaskState.Cancelled },
        [TaskState.ChangesRequested] = new() { TaskState.Queued, TaskState.Ready, TaskState.Blocked, TaskState.Cancelled },
        [TaskState.Accepted] = new() { TaskState.MergePending, TaskState.Superseded },
        [TaskState.MergePending] = new() { TaskState.Merged, TaskState.ChangesRequested, TaskState.Blocked, TaskState.Cancelled },
        [TaskState.Merged] = new() { TaskState.Published },
        [TaskState.Published] = new(),
        [TaskState.Cancelled] = new() { TaskState.Draft, TaskState.Ready },
        [TaskState.Failed] = new() { TaskState.Ready, TaskState.Queued, TaskState.Superseded, TaskState.Cancelled },
        [TaskState.InterruptedUnknown] = new() { TaskState.Ready, TaskState.Queued, TaskState.Failed, TaskState.Cancelled },
        [TaskState.Superseded] = new()
    };

    public static bool CanTransition(TaskState from, TaskState to)
    {
        if (from == to) return true;
        return Allowed.TryGetValue(from, out var set) && set.Contains(to);
    }

    public static void EnsureTransition(TaskState from, TaskState to)
    {
        if (!CanTransition(from, to))
            throw new InvalidOperationException($"不允许的任务状态转换: {from} -> {to}");
    }

    public static string ToDisplayZh(TaskState state) => state switch
    {
        TaskState.Draft => "草稿",
        TaskState.Ready => "就绪",
        TaskState.Queued => "排队中",
        TaskState.Claimed => "已认领",
        TaskState.Running => "执行中",
        TaskState.WaitingInput => "待人工输入",
        TaskState.WaitingBudget => "待预算授权",
        TaskState.Blocked => "被阻塞",
        TaskState.Submitted => "已提交",
        TaskState.Reviewing => "审查中",
        TaskState.ChangesRequested => "退回修改",
        TaskState.Accepted => "已验收",
        TaskState.MergePending => "待合并",
        TaskState.Merged => "已合并",
        TaskState.Published => "已发布",
        TaskState.Cancelled => "已取消",
        TaskState.Failed => "已失败",
        TaskState.InterruptedUnknown => "中断状态未知",
        TaskState.Superseded => "已替代",
        _ => state.ToString()
    };
}
