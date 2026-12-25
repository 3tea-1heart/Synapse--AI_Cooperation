using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Synapse.Adapters;
using Synapse.Core;

namespace Synapse.Desktop;

public partial class MainWindow : Window
{
    private readonly SynapseService _service;
    private readonly AdapterRegistry _registry;
    private readonly List<AdapterDiscovery> _lastDiscoveries = [];
    private string? _selectedProjectId;
    private string _currentChannel = "discussion";
    private bool _isInitializing = true;

    public MainWindow()
    {
        InitializeComponent();
        _service = new SynapseService();
        _registry = AdapterRegistry.CreateDefault();
        _service.StateChanged += () => Dispatcher.InvokeAsync(RefreshAllViews);
        _service.EventPublished += _ => Dispatcher.InvokeAsync(RefreshLogs);

        ChkDemoMode.IsChecked = _service.Settings.DemoModeEnabled;
        _isInitializing = false;
        RefreshAllViews();
        Loaded += async (_, _) => await RunProbeAllAsync(silentIfFast: true);
        Closed += (_, _) => _service.Dispose();
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        PageOverview.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        PageProjects.Visibility = tag == "projects" ? Visibility.Visible : Visibility.Collapsed;
        PageTasks.Visibility = tag == "tasks" ? Visibility.Visible : Visibility.Collapsed;
        PageComms.Visibility = tag == "comms" ? Visibility.Visible : Visibility.Collapsed;
        PageDecisions.Visibility = tag == "decisions" ? Visibility.Visible : Visibility.Collapsed;
        PageLogs.Visibility = tag == "logs" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnProbeAll_Click(object sender, RoutedEventArgs e) => await RunProbeAllAsync(false);

    private async Task RunProbeAllAsync(bool silentIfFast)
    {
        BtnProbeAll.IsEnabled = false;
        TopStatusHint.Text = "正在只读探测本机 Harness 协议（零模型消耗）…";
        try
        {
            _lastDiscoveries.Clear();
            var includeDemo = _service.Settings.DemoModeEnabled;
            foreach (var adapter in _registry.ListAll(includeDemo))
            {
                _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
                var d = await adapter.ProbeAsync(ov);
                _lastDiscoveries.Add(d);

                var agentId = $"agent-{adapter.HarnessId}";
                if (!adapter.IsDemo)
                {
                    var existing = _service.Store.GetAgent(agentId);
                    _service.Store.UpsertAgent(new AgentInstance(
                        AgentId: agentId,
                        DisplayName: adapter.DisplayName,
                        HarnessId: adapter.HarnessId,
                        AdapterId: adapter.AdapterId,
                        Role: existing?.Role ?? (adapter.HarnessId == "codex" ? "engineer/reviewer" : "engineer"),
                        ModelName: existing?.ModelName ?? (d.Version ?? "default"),
                        AccountId: adapter.HarnessId == "codex" ? "acc-codex-local" : $"acc-{adapter.HarnessId}",
                        ExecutableOverride: ov,
                        ConnectionState: d.ConnectionState,
                        WorkState: d.ConnectionState == ConnectionState.Connected ? WorkState.Idle : WorkState.Uncertain,
                        CurrentProjectId: existing?.CurrentProjectId,
                        CurrentTaskId: existing?.CurrentTaskId,
                        CurrentSessionId: null,
                        CurrentWorkspacePath: null,
                        LastEventAtUtc: d.ProbedAtUtc,
                        StatusDetail: d.BlockerReason ?? d.Evidence,
                        Capabilities: d.Capabilities,
                        Enabled: existing?.Enabled ?? true,
                        IsManagedSession: d.ConnectionState == ConnectionState.Connected,
                        IsDemo: false));
                }

                if (d.ConnectionState == ConnectionState.Connected && !adapter.IsDemo)
                {
                    var (acc, quotas) = await adapter.ReadQuotaSnapshotAsync(ov);
                    if (acc is not null) _service.Store.UpsertAccount(acc);
                    foreach (var q in quotas) _service.Store.UpsertQuota(q);
                }
            }

            TopStatusHint.Text = $"探测完成：{DateTime.Now:HH:mm:ss}（已连接 {_lastDiscoveries.Count(x => x.ConnectionState == ConnectionState.Connected && !x.IsDemo)} 个真实适配器）";
            RefreshAllViews();
        }
        catch (Exception ex)
        {
            TopStatusHint.Text = "探测异常：" + PathSecurity.RedactSecrets(ex.Message);
            if (!silentIfFast) MessageBox.Show(ex.Message, "探测错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnProbeAll.IsEnabled = true;
        }
    }

    private void RefreshAllViews()
    {
        var s = _service.Settings;
        DemoBannerBadge.Visibility = s.DemoModeEnabled ? Visibility.Visible : Visibility.Collapsed;
        EmergencyBadge.Visibility = s.EmergencyStopActive ? Visibility.Visible : Visibility.Collapsed;
        BtnTogglePause.Content = s.DispatchPaused ? "恢复派单" : "暂停派单";
        BtnEmergencyStop.Content = s.EmergencyStopActive ? "解除急停" : "急停";
        TxtRootsInfo.Text = $"数据根目录：{s.ManagedDataRoot}\n托管工作区根：{s.ManagedWorkspacesRoot}\n数据库路径：{PathSecurity.RedactSecrets(_service.Store.DatabasePath)}";

        var projects = _service.Store.ListProjects(includeDemo: s.DemoModeEnabled);
        _isInitializing = true;
        ProjectSelector.ItemsSource = projects;
        ProjectSelector.DisplayMemberPath = "Name";
        ProjectSelector.SelectedValuePath = "ProjectId";
        if (projects.Count > 0)
        {
            if (_selectedProjectId is null || !projects.Any(p => p.ProjectId == _selectedProjectId))
                _selectedProjectId = projects[0].ProjectId;
            ProjectSelector.SelectedValue = _selectedProjectId;
        }
        else
        {
            _selectedProjectId = null;
        }
        _isInitializing = false;

        var agents = _service.Store.ListAgents(includeDemo: s.DemoModeEnabled);
        var quotas = _service.Store.ListQuotas(includeDemo: s.DemoModeEnabled);
        var realQuotas = quotas.Where(q => !q.IsDemo && q.Kind == QuotaKind.Percentage && q.Remaining.HasValue).ToList();
        var pendingDecs = _service.Store.ListDecisions(status: DecisionStatus.Pending, includeDemo: s.DemoModeEnabled);
        var allTasks = _service.Store.ListTasks(includeDemo: s.DemoModeEnabled);

        KpiConnected.Text = agents.Count(a => !a.IsDemo && a.ConnectionState == ConnectionState.Connected).ToString();
        KpiConnectedSub.Text = $"总计 {agents.Count(a => !a.IsDemo)} 真实 / {agents.Count(a => a.IsDemo)} Demo";
        KpiProjects.Text = projects.Count.ToString();
        KpiTasksSub.Text = $"活跃任务 {allTasks.Count(t => t.State is TaskState.Running or TaskState.Claimed)} / 总计 {allTasks.Count}";
        KpiDecisions.Text = pendingDecs.Count.ToString();
        NavDecisions.Content = pendingDecs.Count > 0 ? $"验收与决策中心 ({pendingDecs.Count})" : "验收与决策中心";

        if (realQuotas.Count > 0)
        {
            var minQ = realQuotas.OrderBy(q => q.Remaining!.Value).First();
            KpiQuota.Text = $"{minQ.Remaining:0}%";
            KpiQuotaSub.Text = $"{minQ.LimitId} · 推导值";
        }
        else
        {
            KpiQuota.Text = "未知";
            KpiQuotaSub.Text = "未获取官方剩余百分比";
        }

        AgentCardsControl.ItemsSource = agents.Select(a => BuildAgentCardVm(a, quotas)).ToList();

        ProjectsList.ItemsSource = projects.Select(p => new
        {
            p.Name,
            p.RootPath,
            GitBadge = !p.IsGitRepo ? "非 Git" : p.IsDirty ? "Git (Dirty)" : "Git (Clean)",
            BranchHead = p.IsGitRepo ? $"{p.Branch ?? "detached"} @ {(p.HeadSha is { Length: >= 7 } ? p.HeadSha[..7] : p.HeadSha)}" : "-",
            p.GitStatusSummary
        }).ToList();

        var projTasks = _selectedProjectId is null ? [] : _service.Store.ListTasks(_selectedProjectId, includeDemo: s.DemoModeEnabled);
        TasksList.ItemsSource = projTasks.Select(t => new TaskVm(t)).ToList();

        if (_selectedProjectId is not null)
        {
            var proj = _service.Store.GetProject(_selectedProjectId);
            if (proj is not null)
                SuggestionsList.ItemsSource = DispatchScheduler.ComputeSuggestions(projTasks, agents, quotas, s, proj);
            var msgs = _service.Store.ListMessages(_selectedProjectId, string.IsNullOrEmpty(_currentChannel) ? null : _currentChannel, 0, 200);
            MessagesList.ItemsSource = msgs.Select(x => new
            {
                TimeLocal = x.Message.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"),
                Channel = "#" + x.Message.Channel,
                x.Message.SenderId,
                x.Message.HopCount,
                x.Message.Body
            }).ToList();
        }
        else
        {
            SuggestionsList.ItemsSource = null;
            MessagesList.ItemsSource = null;
        }

        DecisionsList.ItemsSource = _service.Store.ListDecisions(includeDemo: s.DemoModeEnabled)
            .Select(d => new DecisionVm(d)).ToList();

        AdaptersList.ItemsSource = _lastDiscoveries.Select(d => new
        {
            d.DisplayName,
            d.Protocol,
            d.ConnectionState,
            Version = d.Version ?? "-",
            Summary = d.BlockerReason is null ? d.Evidence : $"{d.Evidence} | {d.BlockerReason}"
        }).ToList();

        RefreshLogs();
        StatusFooterRight.Text = $"已更新 {DateTime.Now:HH:mm:ss}";
    }

    private void RefreshLogs()
    {
        var events = _service.Store.ListEvents(_selectedProjectId, limit: 200);
        EventsList.ItemsSource = events.Select(e => new
        {
            e.Sequence,
            TimeLocal = e.TsUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            e.SourceAdapter,
            e.Kind,
            e.Summary
        }).ToList();
    }

    private object BuildAgentCardVm(AgentInstance a, List<QuotaSnapshot> quotas)
    {
        var aq = quotas.Where(q => string.Equals(q.AccountId, a.AccountId, StringComparison.OrdinalIgnoreCase)).ToList();
        var quotaText = aq.Count == 0
            ? "额度：未知（未返回公开余额接口）"
            : "额度：" + string.Join(" · ", aq.Take(2).Select(q => q.Remaining.HasValue
                ? $"{q.LimitId} 剩 {q.Remaining:0.##}{q.Unit} ({(q.IsRemainingDerived ? "推导" : q.Source)})"
                : $"{q.LimitId} 未知"));

        var (connText, bg, fg) = a.ConnectionState switch
        {
            ConnectionState.Connected => ("可连接", new SolidColorBrush(Color.FromRgb(22, 54, 36)), new SolidColorBrush(Color.FromRgb(134, 239, 172))),
            ConnectionState.ProcessDetectedUnknown => ("进程在跑·状态未知", new SolidColorBrush(Color.FromRgb(64, 48, 18)), new SolidColorBrush(Color.FromRgb(253, 230, 138))),
            ConnectionState.NotInstalled => ("CLI未安装", new SolidColorBrush(Color.FromRgb(42, 46, 56)), new SolidColorBrush(Color.FromRgb(180, 190, 206))),
            ConnectionState.UnsupportedInterface => ("无本地接口", new SolidColorBrush(Color.FromRgb(64, 28, 32)), new SolidColorBrush(Color.FromRgb(252, 165, 165))),
            _ => (a.ConnectionState.ToString(), new SolidColorBrush(Color.FromRgb(64, 28, 32)), new SolidColorBrush(Color.FromRgb(252, 165, 165)))
        };

        var workZh = a.WorkState switch
        {
            WorkState.Idle => "空闲",
            WorkState.Running => "执行中",
            WorkState.Queued => "排队中",
            WorkState.WaitingApproval => "等审批",
            WorkState.Blocked => "被阻塞",
            _ => "未知"
        };

        var lastEv = a.LastEventAtUtc.HasValue ? a.LastEventAtUtc.Value.ToLocalTime().ToString("HH:mm:ss") : "-";
        return new
        {
            a.DisplayName,
            ConnectionText = connText,
            BadgeBg = bg,
            BadgeFg = fg,
            MetaLine = $"{a.AdapterId} · {a.Role} · 探测 {lastEv}",
            WorkLine = a.IsManagedSession ? $"工作状态：{workZh}（Synapse 托管）" : "工作状态：未知（外部桌面客户端）",
            QuotaLine = quotaText,
            Detail = a.StatusDetail ?? ""
        };
    }

    private void ProjectSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _selectedProjectId = ProjectSelector.SelectedValue as string;
        RefreshAllViews();
    }

    private void BtnTogglePause_Click(object sender, RoutedEventArgs e) =>
        _service.SetDispatchPaused(!_service.Settings.DispatchPaused);

    private void BtnEmergencyStop_Click(object sender, RoutedEventArgs e)
    {
        if (_service.Settings.EmergencyStopActive) _service.ClearEmergencyStop();
        else _service.TriggerEmergencyStop("用户在顶部栏触发急停");
    }

    private void ChkDemoMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _service.SetDemoMode(ChkDemoMode.IsChecked == true);
    }

    private void BtnBrowseProject_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要注册的项目根目录（仅只读探测 Git 状态）" };
        if (dlg.ShowDialog() == true)
        {
            TxtProjectPath.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(TxtProjectName.Text))
                TxtProjectName.Text = Path.GetFileName(dlg.FolderName.TrimEnd('\\', '/'));
        }
    }

    private void BtnRegisterProject_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var p = _service.RegisterProject(TxtProjectName.Text, TxtProjectPath.Text);
            _selectedProjectId = p.ProjectId;
            TxtProjectName.Clear();
            TxtProjectPath.Clear();
            RefreshAllViews();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "注册项目失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnCreateTask_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null)
        {
            MessageBox.Show("请先注册并选择一个项目。", "提示");
            return;
        }
        if (string.IsNullOrWhiteSpace(TxtTaskTitle.Text))
        {
            MessageBox.Show("请输入任务标题。", "提示");
            return;
        }
        var scope = TxtTaskScope.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double? budget = double.TryParse(TxtTaskBudget.Text, out var b) ? b : null;
        _service.CreateTask(_selectedProjectId, TxtTaskTitle.Text,
            string.IsNullOrWhiteSpace(TxtTaskGoal.Text) ? TxtTaskTitle.Text : TxtTaskGoal.Text,
            "附产物 SHA-256 并通过独立审查", scopeFiles: scope, budgetCap: budget,
            isDemo: _service.Settings.DemoModeEnabled);
        TxtTaskTitle.Clear();
        TxtTaskGoal.Clear();
        TxtTaskScope.Clear();
    }

    private void BtnProvisionWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (TasksList.SelectedItem is not TaskVm vm)
        {
            MessageBox.Show("请先选中一个任务。", "提示");
            return;
        }
        try
        {
            var res = _service.EnsureTaskWorkspace(vm.TaskId);
            MessageBox.Show($"已就绪：{res.Note}\n路径：{res.WorkspacePath}", "任务工作区");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "创建工作区失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnSubmitTaskReview_Click(object sender, RoutedEventArgs e)
    {
        if (TasksList.SelectedItem is not TaskVm vm || !vm.Raw.IsDemo)
        {
            MessageBox.Show("此快捷按钮仅用于 [DEMO] 任务闭环演练，真实任务请通过授权适配器或 MCP 提交。", "安全提示");
            return;
        }
        await RunDemoEndToEndAsync(vm.Raw);
    }

    private async void BtnRunDemoLoop_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.Settings.DemoModeEnabled)
        {
            ChkDemoMode.IsChecked = true;
        }
        var demoTask = _service.Store.ListTasks(includeDemo: true).FirstOrDefault(t => t.IsDemo && t.State is TaskState.Queued or TaskState.Ready);
        if (demoTask is null)
        {
            MessageBox.Show("当前没有待执行的 Demo 任务。", "提示");
            return;
        }
        await RunDemoEndToEndAsync(demoTask);
    }

    private async Task RunDemoEndToEndAsync(TaskRecord task)
    {
        var ws = _service.EnsureTaskWorkspace(task.TaskId);
        var claimed = _service.ClaimTask(task.TaskId, "demo-worker", _service.Store.GetTask(task.TaskId)!.Version);
        if (!claimed.Success || claimed.Task is null) return;

        _service.Store.UpdateTaskState(task.TaskId, TaskState.Running, "Mock 执行中", claimed.Task.Version);
        var mock = new MockAdapter();
        var res = await mock.RunTaskAsync(
            new AdapterTaskRequest(task.ProjectId, task.TaskId, $"run-{Guid.NewGuid().ToString("N")[..6]}", "demo-worker", ws.WorkspacePath, task.Goal, null),
            ev => { _service.Store.AppendEvent(ev); return Task.CompletedTask; });

        var artPath = Path.Combine(ws.WorkspacePath, "mock-deliverable.md");
        if (res.Succeeded && File.Exists(artPath))
        {
            _service.SubmitArtifact(task.TaskId, "demo-worker", "mock-deliverable.md", PathSecurity.ComputeFileSha256(artPath), "report", new FileInfo(artPath).Length);
            _service.RequestReview(task.TaskId, "demo-worker", "demo-v1");
            _service.SubmitReview(task.TaskId, "demo-reviewer", true, "[DEMO] 独立审查已校验产物哈希与隔离范围，提交董事长最终验收。", ["mock-deliverable.md"]);
        }
        RefreshAllViews();
        MessageBox.Show("[DEMO] 已完成 认领 → 隔离工作区 → Mock 执行 → 产物哈希 → 独立审查 → 决策中心 闭环！\n请切换到“验收与决策中心”查看并最终验收。", "Demo 演练完成");
    }

    private void Channel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string ch)
        {
            _currentChannel = ch;
            CommsTitle.Text = string.IsNullOrEmpty(ch) ? "通信讨论区（全部频道）" : $"通信讨论区（#{ch} · 写消息零额度消耗）";
            RefreshAllViews();
        }
    }

    private void BtnSendMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) return;
        var text = TxtMessageBody.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        var res = _service.PostMessage(_selectedProjectId, string.IsNullOrEmpty(_currentChannel) ? "discussion" : _currentChannel, "董事长", text, source: "ui", isDemo: _service.Settings.DemoModeEnabled);
        if (!res.Sent) MessageBox.Show(res.Note ?? "发送失败", "消息总线");
        else if (res.Note is not null) MessageBox.Show(res.Note, "安全提示");
        TxtMessageBody.Clear();
    }

    private void BtnApproveDecision_Click(object sender, RoutedEventArgs e) => ResolveSelectedDecision(true);
    private void BtnRejectDecision_Click(object sender, RoutedEventArgs e) => ResolveSelectedDecision(false);

    private void ResolveSelectedDecision(bool approve)
    {
        if (DecisionsList.SelectedItem is not DecisionVm vm)
        {
            MessageBox.Show("请先选择一条待处理决策。", "提示");
            return;
        }
        if (!_service.ResolveDecisionAsHuman(vm.DecisionId, approve, TxtDecisionNote.Text))
            MessageBox.Show("该决策已处理或已过期。", "提示");
        TxtDecisionNote.Clear();
    }

    private void BtnAddKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(TxtKnowledgeTitle.Text)) return;
        _service.RecordKnowledge(_selectedProjectId, "decision", TxtKnowledgeTitle.Text, TxtKnowledgeContent.Text, "ui-manual", "董事长");
        TxtKnowledgeTitle.Clear();
        TxtKnowledgeContent.Clear();
        MessageBox.Show("已记录并导出到项目 knowledge/DECISIONS.md", "知识库");
    }

    private void BtnExportKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) return;
        var p = _service.Store.GetProject(_selectedProjectId);
        if (p is null) return;
        _service.Workspaces.ExportProjectKnowledgeMarkdown(p, _service.Settings.ManagedDataRoot, _service.Store.ListKnowledge(p.ProjectId));
        MessageBox.Show($"已导出 Markdown 至 {Path.Combine(_service.Settings.ManagedDataRoot, "projects", PathSecurity.SanitizeIdentifier(p.ProjectId), "knowledge")}", "导出完成");
    }

    private void BtnOpenDataDir_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", _service.Settings.ManagedDataRoot) { UseShellExecute = true });

    private void BtnBackupDb_Click(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(_service.Settings.ManagedDataRoot, "backups", $"state-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite");
        _service.Store.BackupTo(path);
        MessageBox.Show($"已创建 SQLite 安全备份：\n{path}", "备份成功");
    }

    private void BtnSaveManualQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TxtQuotaRem.Text, out var rem))
        {
            MessageBox.Show("请输入有效的数字额度。", "提示");
            return;
        }
        var acc = TxtQuotaAcc.Text.Trim();
        _service.Store.UpsertQuota(new QuotaSnapshot(
            $"q-manual-{acc}", acc, "manual", null, "manual-cap",
            QuotaKind.Calls, TxtQuotaUnit.Text.Trim(), rem, 0, rem, false,
            DateTimeOffset.UtcNow.AddDays(7), DateTimeOffset.UtcNow, QuotaSource.Manual, "manual", "用户手动记录", false));
        RefreshAllViews();
        MessageBox.Show("已保存手动额度记录。", "成功");
    }

    private sealed record TaskVm(TaskRecord Raw)
    {
        public string TaskId => Raw.TaskId;
        public string Title => Raw.Title;
        public string StateZh => TaskStateMachine.ToDisplayZh(Raw.State);
        public int Version => Raw.Version;
        public int Priority => Raw.Priority;
        public string AssignedAgentId => Raw.AssignedAgentId ?? "-";
        public string WorkspacePath => Raw.WorkspacePath ?? "-";
        public string StateReason => Raw.StateReason ?? "";
    }

    private sealed record DecisionVm(DecisionRecord Raw)
    {
        public string DecisionId => Raw.DecisionId;
        public string CategoryZh => Raw.Category switch
        {
            DecisionCategory.Permission => "安全审批",
            DecisionCategory.TaskAcceptance => "交付验收",
            DecisionCategory.MergeApproval => "合并批准",
            DecisionCategory.BudgetApproval => "预算审批",
            DecisionCategory.BlockerResolution => "阻塞处理",
            _ => "产品决策"
        };
        public string Status => Raw.Status.ToString();
        public string Title => Raw.Title;
        public string Detail => Raw.Detail;
        public string RecommendedOption => Raw.RecommendedOption ?? "-";
    }
}
