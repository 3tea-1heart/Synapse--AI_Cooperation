using System.Text.Json;

namespace Synapse.Core;

public sealed record BudgetCheckResult(bool Allowed, string Reason);

public static class PolicyGuard
{
    public static BudgetCheckResult CheckTaskBudget(
        TaskRecord task,
        AgentInstance? agent,
        IReadOnlyList<QuotaSnapshot> quotas,
        SynapseSettings settings)
    {
        if (settings.EmergencyStopActive)
            return new BudgetCheckResult(false, "全局急停已激活，禁止派单或启动任务");

        if (settings.DispatchPaused)
            return new BudgetCheckResult(false, "全局派单已暂停");

        if (task.BudgetCap is null || task.BudgetCap <= 0)
            return new BudgetCheckResult(false, "未设置有效任务预算（budgetCap 为空或 ≤ 0），禁止自动派单");

        if (task.IsDemo || (agent?.IsDemo ?? false))
            return new BudgetCheckResult(true, "演示模式（合成预算，不消耗真实额度）");

        if (agent is not null && !string.IsNullOrEmpty(agent.AccountId))
        {
            var accQuotas = quotas.Where(q => string.Equals(q.AccountId, agent.AccountId, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var q in accQuotas)
            {
                if (q.ResetAtUtc.HasValue && q.ResetAtUtc.Value <= DateTimeOffset.UtcNow && q.Source == QuotaSource.Manual)
                    return new BudgetCheckResult(false, $"手动额度记录 {q.LimitId} 已过期，请刷新或重填");

                if (q.Remaining.HasValue && q.Remaining.Value <= 0)
                    return new BudgetCheckResult(false, $"账户额度耗尽（{q.LimitId} 剩余 {q.Remaining:0.##} {q.Unit}）");
            }

            // Unknown quota on real provider still requires explicit task-level local cap (already verified above > 0)
            if (accQuotas.Count == 0 || accQuotas.All(q => q.Source == QuotaSource.Unknown))
                return new BudgetCheckResult(true, $"额度未知，按显式任务上限（{task.BudgetCap} {task.BudgetUnit}）放行单次受控执行");
        }

        return new BudgetCheckResult(true, $"预算校验通过（上限 {task.BudgetCap} {task.BudgetUnit}）");
    }

    public static (bool Allowed, string? Reason) CheckCrossAgentWake(int nextHopCount, SynapseSettings settings)
    {
        if (settings.EmergencyStopActive)
            return (false, "全局急停中，禁止跨 AI 自动唤醒");
        if (nextHopCount > settings.MaxCrossAgentHops)
            return (false, $"已达因果链最大自动唤醒跳数（{settings.MaxCrossAgentHops}），需人工续期");
        return (true, null);
    }

    public static (bool Allowed, string? Reason) CheckAutoRework(TaskRecord task, SynapseSettings settings)
    {
        if (task.AutoReworkCount >= settings.MaxAutoReworkCount)
            return (false, $"已达最大自动退回修改次数（{settings.MaxAutoReworkCount}），转为等待人工决策");
        return (true, null);
    }
}

public static class DispatchScheduler
{
    public static List<DispatchSuggestion> ComputeSuggestions(
        IReadOnlyList<TaskRecord> tasks,
        IReadOnlyList<AgentInstance> agents,
        IReadOnlyList<QuotaSnapshot> quotas,
        SynapseSettings settings,
        ProjectRecord project)
    {
        var suggestions = new List<DispatchSuggestion>();
        var activeTasks = tasks.Where(t => t.State is TaskState.Claimed or TaskState.Running).ToList();
        var completedTaskIds = tasks
            .Where(t => t.State is TaskState.Accepted or TaskState.Merged or TaskState.Published)
            .Select(t => t.TaskId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidateTasks = tasks
            .Where(t => t.State is TaskState.Ready or TaskState.Queued or TaskState.ChangesRequested)
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.CreatedAtUtc)
            .ToList();

        foreach (var task in candidateTasks)
        {
            var deps = WorkspaceManager.ParseStringArray(task.DependenciesJson);
            var unmetDeps = deps.Where(d => !completedTaskIds.Contains(d)).ToList();
            if (unmetDeps.Count > 0)
            {
                suggestions.Add(new DispatchSuggestion(task.TaskId, task.Title, null, null, false,
                    "等待前置依赖完成", $"未完成依赖: {string.Join(", ", unmetDeps)}"));
                continue;
            }

            if (activeTasks.Count >= Math.Max(1, project.MaxConcurrency))
            {
                suggestions.Add(new DispatchSuggestion(task.TaskId, task.Title, null, null, false,
                    "项目并发已满", $"当前活跃 {activeTasks.Count}/{project.MaxConcurrency}"));
                continue;
            }

            var conflict = activeTasks.FirstOrDefault(a =>
                a.TaskId != task.TaskId && WorkspaceManager.HasFileScopeConflict(a.ScopeFilesJson, task.ScopeFilesJson));
            if (conflict is not null)
            {
                suggestions.Add(new DispatchSuggestion(task.TaskId, task.Title, null, null, false,
                    "存在文件范围冲突，已自动串行化", $"与活跃任务 [{conflict.Title}] 作用域重叠"));
                continue;
            }

            // Filter capable idle agents
            var eligible = agents
                .Where(a => a.Enabled)
                .Where(a => a.IsDemo == task.IsDemo)
                .Where(a => a.ConnectionState == ConnectionState.Connected)
                .Where(a => a.Capabilities.HasFlag(AdapterCapabilities.Send))
                .Where(a => a.WorkState == WorkState.Idle)
                .Where(a => string.IsNullOrEmpty(task.AllowedAdapter) || string.Equals(a.AdapterId, task.AllowedAdapter, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (eligible.Count == 0)
            {
                var why = agents.Any(a => a.IsDemo == task.IsDemo && a.ConnectionState == ConnectionState.Connected && a.WorkState != WorkState.Idle)
                    ? "可连接 Agent 均处于忙碌或等待状态"
                    : "暂无可主动派单且已连接的 Agent（请检查适配器连接或使用人工/MCP认领）";
                suggestions.Add(new DispatchSuggestion(task.TaskId, task.Title, null, null, false,
                    "暂无可用执行者", why));
                continue;
            }

            // Score candidates deterministically (zero LLM cost)
            var ranked = eligible
                .Select(a => (Agent: a, Score: ScoreAgent(a, task)))
                .OrderByDescending(x => x.Score)
                .First();

            var budgetCheck = PolicyGuard.CheckTaskBudget(task, ranked.Agent, quotas, settings);
            var rationale = $"角色匹配度优先 · {ranked.Agent.DisplayName} ({ranked.Agent.AdapterId}) 空闲可连接 · 无文件冲突 · {budgetCheck.Reason}";

            suggestions.Add(new DispatchSuggestion(
                task.TaskId,
                task.Title,
                ranked.Agent.AgentId,
                ranked.Agent.DisplayName,
                budgetCheck.Allowed && project.AutoDispatchEnabled,
                rationale,
                budgetCheck.Allowed ? null : budgetCheck.Reason));
        }

        return suggestions;
    }

    private static int ScoreAgent(AgentInstance agent, TaskRecord task)
    {
        int score = 0;
        if (!string.IsNullOrEmpty(task.AssignedAgentId) && string.Equals(agent.AgentId, task.AssignedAgentId, StringComparison.OrdinalIgnoreCase))
            score += 50;
        if (!string.IsNullOrEmpty(task.Role) && agent.Role.Contains(task.Role, StringComparison.OrdinalIgnoreCase))
            score += 30;
        if (agent.Capabilities.HasFlag(AdapterCapabilities.QuotaRead))
            score += 10;
        if (agent.Capabilities.HasFlag(AdapterCapabilities.Stream))
            score += 5;
        return score;
    }
}
