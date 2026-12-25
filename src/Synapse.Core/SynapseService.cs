using System.Security.Cryptography;
using System.Text.Json;

namespace Synapse.Core;

public sealed class SynapseService : IDisposable
{
    public SynapseStore Store { get; }
    public WorkspaceManager Workspaces { get; }
    public SynapseSettings Settings { get; private set; }
    public bool IsCoordinatorOwner { get; }
    private Mutex? _coordinatorMutex;

    public event Action<EventEnvelope>? EventPublished;
    public event Action? StateChanged;

    public SynapseService(string? customDataRoot = null, string? customWorkspacesRoot = null, bool isCoordinatorOwner = false)
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultDataRoot = string.IsNullOrWhiteSpace(customDataRoot)
            ? Path.Combine(localApp, "Synapse")
            : Path.GetFullPath(customDataRoot);
        var defaultWorkspacesRoot = string.IsNullOrWhiteSpace(customWorkspacesRoot)
            ? Path.Combine(defaultDataRoot, "workspaces")
            : Path.GetFullPath(customWorkspacesRoot);

        Directory.CreateDirectory(defaultDataRoot);
        Directory.CreateDirectory(defaultWorkspacesRoot);

        Store = new SynapseStore(Path.Combine(defaultDataRoot, "state.sqlite"));
        Workspaces = new WorkspaceManager();
        Settings = Store.LoadSettings(defaultDataRoot, defaultWorkspacesRoot);

        // S01 fix: ONLY the single OS-mutex-protected Coordinator may recover expired leases!
        // Secondary Bridge/CLI/status processes MUST NEVER mutate live Running/Claimed tasks.
        if (isCoordinatorOwner)
        {
            var mutexName = @"Local\Synapse.Coordinator." + PathSecurity.ComputeTextSha256(defaultDataRoot.ToLowerInvariant())[..16];
            try
            {
                var m = new Mutex(initiallyOwned: false, name: mutexName);
                if (m.WaitOne(0, exitContext: false))
                {
                    _coordinatorMutex = m;
                    IsCoordinatorOwner = true;
                    var recovered = Store.RecoverInterruptedRunsAfterRestart(includeUnexpiredLeases: false);
                    if (recovered > 0)
                    {
                        EmitEvent("synapse-core", "internal", null, null, null, null,
                            EventKind.Failure, new { recoveredTasks = recovered },
                            $"协调器启动恢复：将 {recovered} 个租约已过期的未终态任务标记为“中断状态未知”（禁止自动重发 prompt）");
                    }
                }
                else
                {
                    m.Dispose();
                }
            }
            catch (AbandonedMutexException ex)
            {
                // Previous coordinator crashed; we now hold the mutex safely
                _coordinatorMutex = ex.Mutex;
                IsCoordinatorOwner = true;
                var recovered = Store.RecoverInterruptedRunsAfterRestart(includeUnexpiredLeases: false);
                if (recovered > 0)
                {
                    EmitEvent("synapse-core", "internal", null, null, null, null,
                        EventKind.Failure, new { recoveredTasks = recovered },
                        $"接管异常退出协调器：恢复 {recovered} 个租约过期任务为“中断状态未知”");
                }
            }
        }
    }

    // --- Auth Token Management for MCP/CLI ---
    public (string PlainToken, AgentToken Record) IssueScopedToken(string agentId, string projectId, string scopes = "read,write,message,task", TimeSpan? ttl = null)
    {
        var rawBytes = RandomNumberGenerator.GetBytes(24);
        var plain = "syn_" + Convert.ToHexString(rawBytes).ToLowerInvariant();
        var hash = PathSecurity.ComputeTextSha256(plain);
        var now = DateTimeOffset.UtcNow;
        var rec = new AgentToken(
            TokenId: $"tok-{Guid.NewGuid():N}"[..16],
            TokenHash: hash,
            AgentId: agentId,
            ProjectId: projectId,
            Scopes: scopes,
            CreatedAtUtc: now,
            ExpiresAtUtc: ttl.HasValue ? now.Add(ttl.Value) : null,
            Revoked: false);
        Store.InsertToken(rec);
        return (plain, rec);
    }

    public AgentToken AuthenticateToken(string plainToken, string? requiredProjectId = null, string? requiredScope = null)
    {
        if (string.IsNullOrWhiteSpace(plainToken))
            throw new UnauthorizedAccessException("缺少 Synapse 会话令牌");
        var hash = PathSecurity.ComputeTextSha256(plainToken.Trim());
        var tok = Store.FindTokenByHash(hash) ?? throw new UnauthorizedAccessException("无效的 Synapse 会话令牌");
        if (tok.Revoked) throw new UnauthorizedAccessException("令牌已被撤销");
        if (tok.ExpiresAtUtc.HasValue && tok.ExpiresAtUtc.Value <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("令牌已过期");
        if (!string.IsNullOrEmpty(requiredProjectId) && tok.ProjectId != "*" && !string.Equals(tok.ProjectId, requiredProjectId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"跨项目访问被拒绝：令牌仅授权项目 {tok.ProjectId}");
        if (!string.IsNullOrEmpty(requiredScope) && !HasScope(tok.Scopes, requiredScope))
            throw new UnauthorizedAccessException($"权限不足：令牌缺少能力 '{requiredScope}'");
        return tok;
    }

    public static bool HasScope(string scopesCsv, string requiredScope)
    {
        if (string.IsNullOrWhiteSpace(scopesCsv)) return false;
        var scopes = scopesCsv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (scopes.Contains("*") || scopes.Contains(requiredScope)) return true;
        // Legacy "write" grants task/message/progress/artifact/review writes, while "read" NEVER grants writes!
        if (requiredScope is "message:write" or "task:claim" or "progress:write" or "artifact:submit" or "review:submit")
            return scopes.Contains("write");
        return false;
    }

    // --- Global Controls ---
    public void TriggerEmergencyStop(string reason = "用户触发全局急停")
    {
        Settings = Settings with { EmergencyStopActive = true, DispatchPaused = true };
        Store.SaveSettings(Settings);
        EmitEvent("synapse-core", "internal", null, null, null, null,
            EventKind.Failure, new { emergencyStop = true, reason }, $"全局急停已激活：{reason}");
        StateChanged?.Invoke();
    }

    public void ClearEmergencyStop()
    {
        Settings = Settings with { EmergencyStopActive = false };
        Store.SaveSettings(Settings);
        EmitEvent("synapse-core", "internal", null, null, null, null,
            EventKind.Progress, new { emergencyStop = false }, "已解除全局急停（派单暂停状态保持独立）");
        StateChanged?.Invoke();
    }

    public void SetDispatchPaused(bool paused)
    {
        Settings = Settings with { DispatchPaused = paused };
        Store.SaveSettings(Settings);
        StateChanged?.Invoke();
    }

    public void SetDemoMode(bool enabled)
    {
        Settings = Settings with { DemoModeEnabled = enabled };
        Store.SaveSettings(Settings);
        if (enabled) SeedDemoData();
        else Store.DeleteDemoData();
        StateChanged?.Invoke();
    }

    public void SetAdapterPathOverride(string adapterId, string path)
    {
        var map = new Dictionary<string, string>(Settings.AdapterPathOverrides, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path)) map.Remove(adapterId);
        else map[adapterId] = path.Trim();
        Settings = Settings with { AdapterPathOverrides = map };
        Store.SaveSettings(Settings);
        StateChanged?.Invoke();
    }

    public void UpdateManagedRoots(string dataRoot, string workspacesRoot)
    {
        Settings = Settings with { ManagedDataRoot = Path.GetFullPath(dataRoot), ManagedWorkspacesRoot = Path.GetFullPath(workspacesRoot) };
        Directory.CreateDirectory(Settings.ManagedWorkspacesRoot);
        Store.SaveSettings(Settings);
        StateChanged?.Invoke();
    }

    // --- Projects ---
    public ProjectRecord RegisterProject(string name, string rootPath, string? phaseGoal = null, string? dangerRules = null, int maxConcurrency = 2, bool isDemo = false)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("项目名称不能为空", nameof(name));
        var fullRoot = Path.GetFullPath(rootPath);
        if (PathSecurity.IsUncOrDevicePath(fullRoot))
            throw new SecurityException("禁止注册 UNC 或设备路径作为项目根目录");
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"项目目录不存在: {fullRoot}");

        var git = Workspaces.InspectDirectoryReadOnly(fullRoot);
        var now = DateTimeOffset.UtcNow;
        var id = $"proj-{PathSecurity.SanitizeIdentifier(name).ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}";
        var project = new ProjectRecord(
            ProjectId: id,
            Name: name.Trim(),
            RootPath: fullRoot,
            IsGitRepo: git.IsGitRepo,
            HeadSha: git.HeadSha,
            Branch: git.Branch,
            IsDirty: git.IsDirty,
            GitStatusSummary: git.StatusSummary,
            DocsPath: null,
            PhaseGoal: phaseGoal ?? "建立最小闭环并独立验收",
            DangerRules: dangerRules ?? "禁止 force push、禁止自动发布、禁止修改未授权目录、禁止绕过审批",
            MaxConcurrency: Math.Clamp(maxConcurrency, 1, 8),
            LeadAgentId: null,
            ReviewerAgentId: null,
            AutoDispatchEnabled: false,
            AutoDispatchDailyCap: 2,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            IsDemo: isDemo);

        Store.UpsertProject(project);
        EmitEvent("synapse-core", "internal", id, null, null, null,
            EventKind.Progress, new { project.ProjectId, project.IsGitRepo, project.IsDirty },
            $"已注册项目 [{project.Name}]（{git.StatusSummary}）", isDemo: isDemo);
        StateChanged?.Invoke();
        return project;
    }

    public ProjectRecord RefreshProjectGitStatus(string projectId)
    {
        var p = Store.GetProject(projectId) ?? throw new KeyNotFoundException($"项目不存在: {projectId}");
        var git = Workspaces.InspectDirectoryReadOnly(p.RootPath);
        var updated = p with
        {
            IsGitRepo = git.IsGitRepo,
            HeadSha = git.HeadSha,
            Branch = git.Branch,
            IsDirty = git.IsDirty,
            GitStatusSummary = git.StatusSummary,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        Store.UpsertProject(updated);
        StateChanged?.Invoke();
        return updated;
    }

    // --- Tasks ---
    public TaskRecord CreateTask(
        string projectId,
        string title,
        string goal,
        string acceptanceCriteria,
        IEnumerable<string>? scopeFiles = null,
        IEnumerable<string>? dependencies = null,
        string role = "engineer",
        int priority = 50,
        double? budgetCap = 1,
        string budgetUnit = "calls",
        WorkspaceStrategy workspaceStrategy = WorkspaceStrategy.GitWorktree,
        string? assignedAgentId = null,
        string? reviewerAgentId = null,
        string? allowedAdapter = null,
        bool queueImmediately = true,
        bool isDemo = false)
    {
        var project = Store.GetProject(projectId) ?? throw new KeyNotFoundException($"项目不存在: {projectId}");
        var now = DateTimeOffset.UtcNow;
        var task = new TaskRecord(
            TaskId: $"task-{Guid.NewGuid().ToString("N")[..8]}",
            ProjectId: projectId,
            Title: title.Trim(),
            Goal: goal.Trim(),
            Rationale: "由控制台创建",
            ScopeFilesJson: JsonSerializer.Serialize(scopeFiles?.ToList() ?? []),
            ForbiddenActions: project.DangerRules,
            DependenciesJson: JsonSerializer.Serialize(dependencies?.ToList() ?? []),
            Priority: Math.Clamp(priority, 1, 100),
            Role: role,
            AllowedAdapter: allowedAdapter,
            AssignedAgentId: assignedAgentId,
            ReviewerAgentId: reviewerAgentId,
            BaseCommitOrSnapshot: project.HeadSha,
            WorkspaceStrategy: workspaceStrategy,
            WorkspacePath: null,
            ExpectedArtifactsJson: "[]",
            AcceptanceCriteria: acceptanceCriteria,
            BudgetCap: budgetCap,
            BudgetUnit: budgetUnit,
            MaxRuntimeSeconds: 600,
            MaxTurns: 3,
            State: queueImmediately ? TaskState.Queued : TaskState.Ready,
            StateReason: queueImmediately ? "已入队等待认领/派单" : "就绪待排程",
            Version: 1,
            ClaimedByAgentId: null,
            LeaseExpiresAtUtc: null,
            AutoReworkCount: 0,
            DispatchRationale: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            IsDemo: isDemo);
        Store.InsertTask(task);
        EmitEvent("synapse-core", "internal", projectId, assignedAgentId, null, task.TaskId,
            EventKind.Progress, new { task.TaskId, task.Title, task.State },
            $"创建任务 [{task.Title}]（状态：{TaskStateMachine.ToDisplayZh(task.State)}）", isDemo: isDemo);
        StateChanged?.Invoke();
        return task;
    }

    public (bool Success, string? Error, TaskRecord? Task) ClaimTask(string taskId, string agentId, int expectedVersion, bool allowWhenPaused = false)
    {
        // Cross-process S04 fix: reload fresh EmergencyStop / DispatchPaused directly from SQLite WAL
        // so a long-lived Bridge MCP process immediately honors stop/pause toggled by Desktop!
        Settings = Store.LoadSettings(Settings.ManagedDataRoot, Settings.ManagedWorkspacesRoot);

        if (Settings.EmergencyStopActive)
            return (false, "全局急停中，禁止认领任务", null);
        if (Settings.DispatchPaused && !allowWhenPaused)
            return (false, "派单已暂停，禁止自动认领新任务", null);

        var existing = Store.GetTask(taskId);
        if (existing is null) return (false, "任务不存在", null);

        var project = Store.GetProject(existing.ProjectId);
        if (project is null) return (false, "所属项目不存在", null);

        // S04 fix: enforce budget guard on non-demo task claims
        var agent = Store.GetAgent(agentId);
        var quotas = Store.ListQuotas(agent?.AccountId, includeDemo: existing.IsDemo);
        var budgetCheck = PolicyGuard.CheckTaskBudget(existing, agent, quotas, Settings with { DispatchPaused = allowWhenPaused ? false : Settings.DispatchPaused });
        if (!budgetCheck.Allowed)
            return (false, $"预算/策略阻断：{budgetCheck.Reason}", existing);

        // S04 fix: enforce dependency satisfaction before claim
        var deps = WorkspaceManager.ParseStringArray(existing.DependenciesJson);
        if (deps.Count > 0)
        {
            var completed = Store.ListTasks(existing.ProjectId)
                .Where(t => t.State is TaskState.Accepted or TaskState.Merged or TaskState.Published)
                .Select(t => t.TaskId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unmet = deps.Where(d => !completed.Contains(d)).ToList();
            if (unmet.Count > 0)
                return (false, $"前置依赖未完成：{string.Join(", ", unmet)}", existing);
        }

        // Check file-scope conflicts against currently active tasks in the same project
        var activeTasks = Store.ListTasks(existing.ProjectId)
            .Where(t => t.TaskId != taskId && t.State is TaskState.Claimed or TaskState.Running)
            .ToList();
        var conflict = activeTasks.FirstOrDefault(t => WorkspaceManager.HasFileScopeConflict(t.ScopeFilesJson, existing.ScopeFilesJson));
        if (conflict is not null)
            return (false, $"文件范围冲突：与活跃任务 [{conflict.Title}] 重叠，已阻断并发认领", existing);

        var res = Store.TryClaimTask(taskId, agentId, expectedVersion);
        if (res.Success && res.Task is not null)
        {
            EmitEvent("synapse-core", "internal", res.Task.ProjectId, agentId, null, taskId,
                EventKind.Started, new { agentId, res.Task.Version },
                $"Agent {agentId} 原子认领任务 [{res.Task.Title}]（v{res.Task.Version}）", isDemo: res.Task.IsDemo);
            StateChanged?.Invoke();
        }
        return res;
    }

    public (string WorkspacePath, WorkspaceStrategy Strategy, string Note) EnsureTaskWorkspace(string taskId)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        var project = Store.GetProject(task.ProjectId) ?? throw new KeyNotFoundException($"项目不存在: {task.ProjectId}");
        var res = Workspaces.ProvisionTaskWorkspace(project, task, Settings.ManagedWorkspacesRoot);
        Store.UpdateTaskState(taskId, task.State, res.Note, task.Version, workspacePath: res.WorkspacePath);
        StateChanged?.Invoke();
        return (res.WorkspacePath, res.ActualStrategy, res.Note);
    }

    // --- Messages ---
    public (bool Sent, MessageRecord? Message, string? Note) PostMessage(
        string projectId,
        string channel,
        string authenticatedSenderId,
        string body,
        string? recipientId = null,
        string? taskId = null,
        string? replyToMessageId = null,
        IEnumerable<string>? mentions = null,
        IEnumerable<string>? artifactRefs = null,
        string source = "ui",
        string? causeEventId = null,
        int hopCount = 0,
        bool isDemo = false)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (false, null, "消息内容不能为空");
        if (body.Length > 16000)
            return (false, null, "消息超过长度上限（16000 字符）");

        var sanitizedChannel = string.IsNullOrWhiteSpace(channel) ? "discussion" : channel.Trim().TrimStart('#').ToLowerInvariant();
        var redactedBody = PathSecurity.RedactSecrets(body);
        var injectionFlag = PathSecurity.IsPotentialPromptInjection(redactedBody);
        var contentHash = PathSecurity.ComputeTextSha256($"{sanitizedChannel}|{redactedBody}");

        if (hopCount > 0)
        {
            var hopCheck = PolicyGuard.CheckCrossAgentWake(hopCount, Settings);
            if (!hopCheck.Allowed)
                return (false, null, hopCheck.Reason);
        }

        var msg = new MessageRecord(
            MessageId: $"msg-{Guid.NewGuid().ToString("N")[..10]}",
            ProjectId: projectId,
            Channel: sanitizedChannel,
            SenderId: authenticatedSenderId,
            RecipientId: recipientId,
            TaskId: taskId,
            ReplyToMessageId: replyToMessageId,
            Body: redactedBody,
            MentionsJson: JsonSerializer.Serialize(mentions?.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? []),
            ArtifactRefsJson: JsonSerializer.Serialize(artifactRefs?.ToList() ?? []),
            Source: injectionFlag ? $"{source}:untrusted-flagged" : source,
            CauseEventId: causeEventId ?? $"evt-{Guid.NewGuid().ToString("N")[..8]}",
            HopCount: hopCount,
            ContentHash: contentHash,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            IsDemo: isDemo);

        var res = Store.InsertMessageWithDedup(msg);
        if (!res.Inserted)
            return (false, null, res.Reason);

        var note = injectionFlag ? "消息已记录（检测到疑似提权指令文本，已标记为不可信数据，不会触发授权）" : null;
        EmitEvent("synapse-core", "bus", projectId, authenticatedSenderId, null, taskId,
            EventKind.MessageDelta, new { msg.MessageId, msg.Channel, msg.HopCount, injectionFlag },
            $"[#{msg.Channel}] {msg.SenderId}: {(redactedBody.Length > 80 ? redactedBody[..80] + "…" : redactedBody)}", isDemo: isDemo);
        StateChanged?.Invoke();
        return (true, msg, note);
    }

    public List<(long Seq, MessageRecord Message)> ReadInbox(string projectId, string agentId, long? afterSeq = null, int limit = 50)
    {
        var cursor = afterSeq ?? Store.GetMessageCursor(agentId, projectId);
        return Store.ListMessages(projectId, afterSeq: cursor, limit: limit, recipientOrMentionForAgent: agentId);
    }

    public void AckMessage(string projectId, string agentId, long seq)
    {
        Store.AckMessageCursor(agentId, projectId, seq);
        StateChanged?.Invoke();
    }

    // --- Agent Collaboration / Reporting ---
    public void ReportProgress(string taskId, string agentId, string phase, string evidence, string? runId = null)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        if (runId is not null) Store.UpdateRun(runId, "running", $"{phase}: {evidence}", heartbeatAt: DateTimeOffset.UtcNow);
        EmitEvent("synapse-bridge", "mcp", task.ProjectId, agentId, null, taskId,
            EventKind.Progress, new { phase, evidence }, $"[{phase}] {evidence}", isDemo: task.IsDemo);
        StateChanged?.Invoke();
    }

    public void ReportBlocker(string taskId, string agentId, string blockerType, string detail, IEnumerable<string>? options = null)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        if (TaskStateMachine.CanTransition(task.State, TaskState.Blocked))
            Store.UpdateTaskState(taskId, TaskState.Blocked, $"{blockerType}: {detail}", task.Version);
        Store.InsertDecision(new DecisionRecord(
            DecisionId: $"dec-{Guid.NewGuid().ToString("N")[..8]}",
            ProjectId: task.ProjectId,
            TaskId: taskId,
            AgentId: agentId,
            Category: DecisionCategory.BlockerResolution,
            Title: $"任务阻塞：{task.Title}",
            Detail: $"[{blockerType}] {detail}",
            OptionsJson: JsonSerializer.Serialize(options?.ToList() ?? ["补充信息后继续", "暂停任务", "退回重规划"]),
            RecommendedOption: "补充信息后继续",
            ActionTarget: taskId,
            ActionName: "resolve_blocker",
            Status: DecisionStatus.Pending,
            DecidedBy: null,
            ResolutionNote: null,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddDays(3),
            DecidedAtUtc: null,
            IsDemo: task.IsDemo));
        StateChanged?.Invoke();
    }

    public ArtifactRecord SubmitArtifact(string taskId, string agentId, string relativePath, string sha256, string kind = "patch", long sizeBytes = 0, string? runId = null)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        if (relativePath.Contains("..", StringComparison.Ordinal) || PathSecurity.IsUncOrDevicePath(relativePath))
            throw new SecurityException("产物相对路径非法");
        var art = new ArtifactRecord(
            $"art-{Guid.NewGuid().ToString("N")[..8]}",
            task.ProjectId, taskId, runId, relativePath.Replace('\\', '/'), sha256, kind, sizeBytes, agentId, DateTimeOffset.UtcNow, task.IsDemo);
        Store.InsertArtifact(art);
        EmitEvent("synapse-bridge", "mcp", task.ProjectId, agentId, null, taskId,
            EventKind.Artifact, new { art.RelativePath, art.Sha256, art.Kind },
            $"提交产物 {art.RelativePath} (sha256:{art.Sha256[..Math.Min(12, art.Sha256.Length)]})", isDemo: task.IsDemo);
        StateChanged?.Invoke();
        return art;
    }

    public void RequestReview(string taskId, string agentId, string revision)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        if (TaskStateMachine.CanTransition(task.State, TaskState.Submitted))
            Store.UpdateTaskState(taskId, TaskState.Submitted, $"已提交待审查（{revision}）", task.Version);
        PostMessage(task.ProjectId, "review", agentId, $"任务 [{task.Title}] 已提交审查（版本 {revision}），请独立 reviewer 核验证据。",
            recipientId: task.ReviewerAgentId, taskId: taskId, source: "mcp", isDemo: task.IsDemo);
        StateChanged?.Invoke();
    }

    public void SubmitReview(string taskId, string reviewerAgentId, bool passed, string summary, IEnumerable<string>? evidenceRefs = null)
    {
        var task = Store.GetTask(taskId) ?? throw new KeyNotFoundException($"任务不存在: {taskId}");
        if (string.Equals(task.AssignedAgentId, reviewerAgentId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("独立审查原则：实施 Agent 不能审查自己的任务");

        var targetState = passed ? TaskState.Reviewing : TaskState.ChangesRequested;
        if (passed)
        {
            if (TaskStateMachine.CanTransition(task.State, TaskState.Reviewing))
                Store.UpdateTaskState(taskId, TaskState.Reviewing, $"独立审查通过：{summary}", task.Version);

            Store.InsertDecision(new DecisionRecord(
                DecisionId: $"dec-{Guid.NewGuid().ToString("N")[..8]}",
                ProjectId: task.ProjectId,
                TaskId: taskId,
                AgentId: reviewerAgentId,
                Category: DecisionCategory.TaskAcceptance,
                Title: $"待验收：{task.Title}",
                Detail: $"独立审查（{reviewerAgentId}）结论：通过。\n摘要：{summary}\n证据：{string.Join(", ", evidenceRefs ?? [])}",
                OptionsJson: JsonSerializer.Serialize(new[] { "接受交付", "退回修改", "暂停观察" }),
                RecommendedOption: "接受交付",
                ActionTarget: taskId,
                ActionName: "accept_task",
                Status: DecisionStatus.Pending,
                DecidedBy: null,
                ResolutionNote: null,
                CreatedAtUtc: DateTimeOffset.UtcNow,
                ExpiresAtUtc: null,
                DecidedAtUtc: null,
                IsDemo: task.IsDemo));
        }
        else
        {
            var reworkCheck = PolicyGuard.CheckAutoRework(task, Settings);
            if (reworkCheck.Allowed && TaskStateMachine.CanTransition(task.State, TaskState.ChangesRequested))
            {
                Store.UpdateTaskState(taskId, TaskState.ChangesRequested, $"审查退回：{summary}", task.Version, incrementRework: true);
            }
            else
            {
                ReportBlocker(taskId, reviewerAgentId, "rework_limit", reworkCheck.Reason ?? summary);
            }
        }

        PostMessage(task.ProjectId, "review", reviewerAgentId,
            $"独立审查结果：{(passed ? "通过（待董事长最终验收）" : "退回修改")} — {summary}",
            recipientId: task.AssignedAgentId, taskId: taskId, artifactRefs: evidenceRefs, source: "mcp", isDemo: task.IsDemo);
        StateChanged?.Invoke();
    }

    // --- Proposals & Knowledge ---
    public TaskProposal ProposeTask(string projectId, string agentId, string title, string proposalType = "new_task", string? targetTaskId = null, string? suggestedAgentId = null, object? payload = null)
    {
        var prop = new TaskProposal(
            $"prop-{Guid.NewGuid().ToString("N")[..8]}",
            projectId, agentId, proposalType, targetTaskId, suggestedAgentId, title,
            JsonSerializer.Serialize(payload ?? new { }), "Pending", DateTimeOffset.UtcNow);
        Store.InsertProposal(prop);
        PostMessage(projectId, "decisions", agentId, $"[提案:{proposalType}] {title}", taskId: targetTaskId, source: "mcp");
        StateChanged?.Invoke();
        return prop;
    }

    public KnowledgeEntry RecordKnowledge(string projectId, string category, string title, string content, string sourceRef, string recordedBy)
    {
        var entry = new KnowledgeEntry(
            $"kn-{Guid.NewGuid().ToString("N")[..8]}",
            projectId, category, title, PathSecurity.RedactSecrets(content), sourceRef, recordedBy, DateTimeOffset.UtcNow);
        Store.InsertKnowledge(entry);
        var project = Store.GetProject(projectId);
        if (project is not null)
        {
            Workspaces.ExportProjectKnowledgeMarkdown(project, Settings.ManagedDataRoot, Store.ListKnowledge(projectId));
        }
        StateChanged?.Invoke();
        return entry;
    }

    // --- Human-Only Decisions (AI NEVER self-approves!) ---
    public bool ResolveDecisionAsHuman(string decisionId, bool approve, string? note = null, string humanName = "董事长")
    {
        var d = Store.ListDecisions().FirstOrDefault(x => x.DecisionId == decisionId);
        if (d is null || d.Status != DecisionStatus.Pending) return false;
        if (d.ExpiresAtUtc.HasValue && d.ExpiresAtUtc.Value <= DateTimeOffset.UtcNow)
        {
            Store.ResolveDecision(decisionId, DecisionStatus.Expired, "system", "审批已过期，已自动失效");
            StateChanged?.Invoke();
            return false;
        }

        var ok = Store.ResolveDecision(decisionId, approve ? DecisionStatus.Approved : DecisionStatus.Rejected, humanName, note);
        if (!ok) return false;

        if (d.TaskId is not null)
        {
            var task = Store.GetTask(d.TaskId);
            if (task is not null)
            {
                if (d.Category == DecisionCategory.TaskAcceptance)
                {
                    var next = approve ? TaskState.Accepted : TaskState.ChangesRequested;
                    if (TaskStateMachine.CanTransition(task.State, next))
                        Store.UpdateTaskState(task.TaskId, next, approve ? $"人类验收通过：{note}" : $"人类退回修改：{note}", task.Version);
                }
                else if (d.Category == DecisionCategory.MergeApproval && approve && TaskStateMachine.CanTransition(task.State, TaskState.MergePending))
                {
                    Store.UpdateTaskState(task.TaskId, TaskState.MergePending, $"人类批准合并：{note}", task.Version);
                }
            }
        }
        StateChanged?.Invoke();
        return true;
    }

    public bool TransitionTaskAsHuman(string taskId, TaskState targetState, string reason)
    {
        var task = Store.GetTask(taskId);
        if (task is null) return false;
        var ok = Store.UpdateTaskState(taskId, targetState, reason, task.Version);
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public EventEnvelope EmitEvent(
        string sourceAdapter,
        string protocol,
        string? projectId,
        string? agentId,
        string? sessionId,
        string? taskId,
        EventKind kind,
        object payload,
        string summary,
        string? evidence = null,
        bool isDemo = false,
        string? runId = null)
    {
        var env = new EventEnvelope(
            EventId: $"evt-{Guid.NewGuid().ToString("N")[..10]}",
            SourceAdapter: sourceAdapter,
            Protocol: protocol,
            ProtocolVersion: "1",
            ProjectId: projectId,
            AgentId: agentId,
            SessionId: sessionId,
            RunId: runId,
            TaskId: taskId,
            TsUtc: DateTimeOffset.UtcNow,
            Sequence: 0,
            Kind: kind,
            PayloadJson: JsonSerializer.Serialize(payload),
            Summary: summary,
            SourceEvidence: evidence,
            IsDemo: isDemo);
        var persisted = Store.AppendEvent(env);
        EventPublished?.Invoke(persisted);
        return persisted;
    }

    // --- Strictly Isolated Demo Seed ---
    public void SeedDemoData()
    {
        if (Store.ListProjects(includeDemo: true).Any(p => p.IsDemo)) return;

        var demoDir = Path.Combine(Settings.ManagedDataRoot, "demo-projects", "afterimage-sandbox");
        Directory.CreateDirectory(demoDir);
        var now = DateTimeOffset.UtcNow;

        Store.UpsertAccount(new ProviderAccount("acc-demo-codex", "[DEMO] 合成 Codex 账户", "openai", "demo-plus", "synthetic", now, IsDemo: true));
        Store.UpsertQuota(new QuotaSnapshot("q-demo-1", "acc-demo-codex", "openai", "gpt-5-demo", "demo-5h", QuotaKind.Percentage, "%", 100, 32, 68, true, now.AddHours(3), now, QuotaSource.Manual, "demo-synthetic", "仅演示数据，非真实账号", IsDemo: true));

        Store.UpsertAgent(new AgentInstance("demo-worker", "[DEMO] 演示工程师", "mock", "mock", "engineer", "mock-v1", "acc-demo-codex", null,
            ConnectionState.Connected, WorkState.Idle, null, null, null, null, now, "确定性内存模拟（不消耗额度）",
            AdapterCapabilities.Discover | AdapterCapabilities.Start | AdapterCapabilities.Send | AdapterCapabilities.Stream | AdapterCapabilities.Cancel | AdapterCapabilities.Mcp,
            Enabled: true, IsManagedSession: true, IsDemo: true));
        Store.UpsertAgent(new AgentInstance("demo-reviewer", "[DEMO] 演示审查员", "mock", "mock", "reviewer", "mock-v1", "acc-demo-codex", null,
            ConnectionState.Connected, WorkState.Idle, null, null, null, null, now, "独立审查模拟节点",
            AdapterCapabilities.Discover | AdapterCapabilities.Start | AdapterCapabilities.Send | AdapterCapabilities.Stream | AdapterCapabilities.Cancel | AdapterCapabilities.Mcp,
            Enabled: true, IsManagedSession: true, IsDemo: true));

        var proj = RegisterProject("[DEMO] Afterimage 演练沙盒", demoDir, "演示多 AI 协作与验收闭环", isDemo: true);
        var t1 = CreateTask(proj.ProjectId, "[DEMO] 补齐导出模块单元测试", "为无损导出路径补充边界测试与校验哈希", "测试全部通过并附 SHA256",
            scopeFiles: ["tests/export.test.js"], role: "engineer", priority: 80, budgetCap: 2, workspaceStrategy: WorkspaceStrategy.IsolatedSnapshot,
            assignedAgentId: "demo-worker", reviewerAgentId: "demo-reviewer", allowedAdapter: "mock", isDemo: true);
        var t2 = CreateTask(proj.ProjectId, "[DEMO] 独立审查导出 diff", "复核演示任务的改动、副作用与证据一致性", "输出独立 review 结论",
            scopeFiles: ["docs/review.md"], dependencies: [t1.TaskId], role: "reviewer", priority: 70, budgetCap: 1, workspaceStrategy: WorkspaceStrategy.ReadOnlyReference,
            assignedAgentId: "demo-reviewer", reviewerAgentId: "demo-worker", allowedAdapter: "mock", isDemo: true);

        PostMessage(proj.ProjectId, "discussion", "demo-worker", "[DEMO] 已收到沙盒任务，准备在隔离副本中补充导出边界测试。", taskId: t1.TaskId, source: "demo", isDemo: true);
        PostMessage(proj.ProjectId, "handoff", "demo-reviewer", "[DEMO] 我将在你 submit_artifact 后从独立基线进行审查，不写入你的工作区。", taskId: t2.TaskId, source: "demo", isDemo: true);
    }

    public void Dispose()
    {
        if (_coordinatorMutex is not null)
        {
            try { _coordinatorMutex.ReleaseMutex(); } catch { }
            _coordinatorMutex.Dispose();
            _coordinatorMutex = null;
        }
        Store.Dispose();
    }
}
