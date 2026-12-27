using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Synapse.Adapters;
using Synapse.Core;

namespace Synapse.Desktop;

public partial class MainWindow : Window
{
    private readonly SynapseService _service;
    private readonly AdapterRegistry _registry;
    private readonly List<AdapterDiscovery> _lastDiscoveries = [];
    private readonly ObservableCollection<CockpitBubbleVm> _chatBubbles = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _cachedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new();
    private readonly DispatcherTimer _syncTimer;

    private string? _selectedProjectId;
    private string _activeAdapterId = "workbuddy-acp";
    private string _currentChannel = "";
    private bool _filterToActiveAgent = false;
    private bool _isInitializing = true;
    private int _selectionGeneration = 0;
    private string? _lastAiReplyText;
    private string? _lastAiSender;
    private string? _lastAiProjectId;

    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private RunActivity? _activity;
    private CockpitBubbleVm? _streamBubble;
    private string? _runProjectId;
    private string _runLabel = "";
    private bool _selectionDeferred;
    private string? _runAgentId;

    private bool ViewingRun() =>
        _selectedProjectId == _runProjectId &&
        (!_filterToActiveAgent || _runAgentId == $"agent-{_registry.Get(_activeAdapterId)?.HarnessId}");

    private void RefreshRunActivity()
    {
        if (_activity is null) return;
        // Keep the status visible when switching context; never move reply text across projects.
        TxtActivityState.Text = $"{_runLabel} · {_activity.Status}";
        TxtActivityHistory.Text = _activity.History;
        TxtActivityHistory.Visibility = string.IsNullOrEmpty(_activity.History) ? Visibility.Collapsed : Visibility.Visible;
    }

    public MainWindow()
    {
        InitializeComponent();
        // S01 fix: Desktop is the single OS-mutex-protected Coordinator for its data-root!
        _service = new SynapseService(App.CustomDataRoot, isCoordinatorOwner: true);
        _registry = AdapterRegistry.CreateDefault();
        CockpitMessagesControl.ItemsSource = _chatBubbles;

        _service.StateChanged += () => Dispatcher.InvokeAsync(RefreshAllViews);
        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _activityTimer.Tick += (_, _) => RefreshRunActivity();
        _syncTimer.Tick += (_, _) =>
        {
            RefreshLiveFeedAndWaiting();
            if (_activeRuns.IsEmpty) RefreshBoardOnly();
        };

        ChkDemoMode.IsChecked = _service.Settings.DemoModeEnabled;
        _isInitializing = false;
        RefreshAllViews();
        // Render chat & active button immediately on frame 1 (don't wait for async adapter probes!)
        TxtActiveAgentTitle.Text = "WorkBuddy";
        TxtActiveModelPill.Text = "kimi-k3.2-flash";
        BtnCockpitSend.Content = "发送给 WorkBuddy";
        SwitchView("workspace");
        LoadWorkspaceMessages();

        Loaded += async (_, _) =>
        {
            // Keep the regular startup path unchanged. Preview users and CI can
            // choose to inspect the UI before any local adapter is contacted.
            if (Environment.GetCommandLineArgs().Skip(1).Contains("--skip-startup-probes", StringComparer.OrdinalIgnoreCase))
            {
                TopStatusHint.Text = "已跳过启动探测 · 点「刷新」连接";
                _selectionDeferred = true;
                TxtActiveModelPill.Text = "尚未探测";
            }
            else
            {
                await RunProbeAllAsync(silentIfFast: true);
                await SelectAdapterAsync(_activeAdapterId);
            }
            _syncTimer.Start();
        };
        Closed += (_, _) =>
        {
            _activityTimer.Stop();
            _syncTimer.Stop();
            foreach (var kv in _activeRuns) { try { kv.Value.Cancel(); } catch { } }
            _registry.DisposePools();
            _service.Dispose();
        };
    }

    // ─── Navigation (4 Crystal-Clear Views) ──────────────────────────
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        string? tag = (sender as Button)?.Tag as string;
        if (string.IsNullOrEmpty(tag)) return;
        SwitchView(tag);
    }

    private void SwitchView(string tag)
    {
        PageWorkspace.Visibility = tag == "workspace" ? Visibility.Visible : Visibility.Collapsed;
        PageBoard.Visibility = tag == "board" ? Visibility.Visible : Visibility.Collapsed;
        PageFeed.Visibility = tag == "feed" ? Visibility.Visible : Visibility.Collapsed;
        PageQuota.Visibility = tag == "quota" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;

        foreach (var nb in new[] { NavWorkspace, NavBoard, NavFeed, NavQuota, NavSettings })
        {
            var active = Equals(nb.Tag, tag);
            nb.Foreground = active ? new SolidColorBrush(Color.FromRgb(230, 233, 240)) : (Brush)FindResource("TextMuted");
            nb.Background = active ? new SolidColorBrush(Color.FromRgb(35, 40, 56)) : Brushes.Transparent;
            nb.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(94, 106, 210)) : Brushes.Transparent;
            nb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.K: ToggleCommandPalette(); e.Handled = true; break;
                case Key.D1: SwitchView("workspace"); e.Handled = true; break;
                case Key.D2: SwitchView("board"); e.Handled = true; break;
                case Key.D3: SwitchView("feed"); e.Handled = true; break;
                case Key.D4: SwitchView("quota"); e.Handled = true; break;
                case Key.D5: SwitchView("settings"); e.Handled = true; break;
            }
        }
        else if (e.Key == Key.Escape && CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            CommandPaletteOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    // ─── Raycast-style Ctrl+K Command Palette ────────────────────────
    private sealed record PaletteCommand(string Title, string Shortcut, Action Run);
    private List<PaletteCommand> _allPaletteCmds = [];

    private void BtnOpenPalette_Click(object sender, RoutedEventArgs e) => ToggleCommandPalette();

    private void ToggleCommandPalette()
    {
        if (CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            CommandPaletteOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        _allPaletteCmds =
        [
            new("切换到：工作台", "Ctrl+1", () => SwitchView("workspace")),
            new("切换到：任务看板", "Ctrl+2", () => SwitchView("board")),
            new("切换到：AI 动态", "Ctrl+3", () => SwitchView("feed")),
            new("切换到：额度与价格", "Ctrl+4", () => SwitchView("quota")),
            new("切换到：设置", "Ctrl+5", () => SwitchView("settings")),
            new("对话 AI：WorkBuddy (kimi-k3.2-flash / hy4.1-flash 免费)", "AI", () => { SwitchView("workspace"); _ = SelectAdapterAsync("workbuddy-acp"); }),
            new("对话 AI：Codex (gpt-6.2-sol)", "AI", () => { SwitchView("workspace"); _ = SelectAdapterAsync("codex-rpc"); }),
            new("对话 AI：DSH (DeepSeek Harness)", "AI", () => { SwitchView("workspace"); _ = SelectAdapterAsync("dsh-acp"); }),
            new("同步 Git 提交到工作台", "Git", () => BtnSyncGitCommits_Click(this, new RoutedEventArgs())),
            new("同步离线讨论板 DISCUSSION.md", "MD", () => BtnSyncDiscussionMd_Click(this, new RoutedEventArgs())),
            new("刷新所有 AI 状态与额度", "Probe", () => BtnProbeAll_Click(this, new RoutedEventArgs())),
            new("体验 Demo 闭环", "Demo", () => BtnRunDemoLoop_Click(this, new RoutedEventArgs())),
            new("打开本地数据目录", "Dir", () => BtnOpenDataDir_Click(this, new RoutedEventArgs()))
        ];
        TxtPaletteSearch.Clear();
        PaletteList.ItemsSource = _allPaletteCmds;
        PaletteList.SelectedIndex = 0;
        CommandPaletteOverlay.Visibility = Visibility.Visible;
        TxtPaletteSearch.Focus();
    }

    private void TxtPaletteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = TxtPaletteSearch.Text.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allPaletteCmds
            : _allPaletteCmds.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        PaletteList.ItemsSource = filtered;
        if (filtered.Count > 0) PaletteList.SelectedIndex = 0;
    }

    private void TxtPaletteSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Min(PaletteList.Items.Count - 1, PaletteList.SelectedIndex + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Max(0, PaletteList.SelectedIndex - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            RunSelectedPaletteCommand();
            e.Handled = true;
        }
    }

    private void PaletteList_Activate(object sender, MouseButtonEventArgs e) => RunSelectedPaletteCommand();

    private void RunSelectedPaletteCommand()
    {
        if (PaletteList.SelectedItem is PaletteCommand cmd)
        {
            CommandPaletteOverlay.Visibility = Visibility.Collapsed;
            cmd.Run();
        }
    }

    private void PaletteBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == CommandPaletteOverlay)
            CommandPaletteOverlay.Visibility = Visibility.Collapsed;
    }

    // ─── AI Team Roster Selection ────────────────────────────────────
    private async void BtnSelectRosterAgent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string adapterId)
            await SelectAdapterAsync(adapterId);
    }

    private async Task SelectAdapterAsync(string adapterId)
    {
        var adapter = _registry.Get(adapterId) ?? _registry.Get("codex-rpc");
        if (adapter is null) return;
        _selectionDeferred = false;
        _activeAdapterId = adapter.AdapterId;
        // P1.2 fix: guard against async model-list race when user switches rapidly
        var myGen = Interlocked.Increment(ref _selectionGeneration);

        if (!_cachedModels.TryGetValue(adapter.AdapterId, out var models))
        {
            _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
            models = await adapter.ListModelsAsync(ov);
            _cachedModels[adapter.AdapterId] = models;
        }
        if (myGen != Volatile.Read(ref _selectionGeneration)) return;

        CmbCockpitModel.ItemsSource = models;
        var preferred = adapter.AdapterId switch
        {
            "codex-rpc" => "gpt-6.2-sol",
            "workbuddy-acp" => "kimi-k3.2-flash",
            "trae-acp" => "DeepSeek-V4.1-Flash-1214",
            _ => models.FirstOrDefault() ?? "default"
        };
        var picked = models.FirstOrDefault(m => string.Equals(m, preferred, StringComparison.OrdinalIgnoreCase)) ?? preferred;
        CmbCockpitModel.Text = picked;

        var shortName = FeedbackExtractor.ShortAgentName($"agent-{adapter.HarnessId}");
        TxtActiveAgentTitle.Text = shortName;
        TxtActiveModelPill.Text = picked;
        BtnCockpitSend.Content = $"发送给 {shortName}";

        RefreshRosterAndHeader();
        if (_filterToActiveAgent) LoadWorkspaceMessages();
    }

    private void BtnToggleScopeFilter_Click(object sender, RoutedEventArgs e)
    {
        _filterToActiveAgent = !_filterToActiveAgent;
        BtnToggleScopeFilter.Content = _filterToActiveAgent ? "显示：当前AI" : "显示：全队";
        LoadWorkspaceMessages();
    }

    private void CmbCockpitModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbCockpitModel.SelectedItem is string m && !string.IsNullOrWhiteSpace(m))
            TxtActiveModelPill.Text = m;
    }

    private void BtnToggleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        AdvancedOptionsPanel.Visibility = AdvancedOptionsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CmbCockpitTask_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshRosterAndHeader();

    // ─── Probe All Adapters (Read-Only, Zero Model Inference) ────────
    private async void BtnProbeAll_Click(object sender, RoutedEventArgs e)
    {
        await RunProbeAllAsync(false);
        if (_selectionDeferred) await SelectAdapterAsync(_activeAdapterId);
    }

    private async Task RunProbeAllAsync(bool silentIfFast)
    {
        BtnProbeAll.IsEnabled = false;
        TopStatusHint.Text = "正在刷新连接状态…";
        try
        {
            _lastDiscoveries.Clear();
            var includeDemo = _service.Settings.DemoModeEnabled;
            foreach (var adapter in _registry.ListAll(includeDemo))
            {
                _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
                var d = await adapter.ProbeAsync(ov);
                _lastDiscoveries.Add(d);

                if (!adapter.IsDemo)
                {
                    var agentId = $"agent-{adapter.HarnessId}";
                    var existing = _service.Store.GetAgent(agentId);
                    _service.Store.UpsertAgent(new AgentInstance(
                        agentId, adapter.DisplayName, adapter.HarnessId, adapter.AdapterId,
                        existing?.Role ?? (adapter.HarnessId == "codex" ? "reviewer/engineer" : "engineer"),
                        existing?.ModelName ?? (d.Version ?? "default"),
                        adapter.HarnessId == "codex" ? "acc-codex-local" : $"acc-{adapter.HarnessId}",
                        ov, d.ConnectionState,
                        d.ConnectionState == ConnectionState.Connected ? WorkState.Idle : WorkState.Uncertain,
                        existing?.CurrentProjectId, existing?.CurrentTaskId, null, null,
                        d.ProbedAtUtc, d.BlockerReason ?? d.Evidence, d.Capabilities,
                        existing?.Enabled ?? true, d.ConnectionState == ConnectionState.Connected, false));

                    if (d.ConnectionState == ConnectionState.Connected)
                    {
                        var (acc, quotas) = await adapter.ReadQuotaSnapshotAsync(ov);
                        if (acc is not null) _service.Store.UpsertAccount(acc);
                        foreach (var q in quotas) _service.Store.UpsertQuota(q);
                    }
                }
            }

            TopStatusHint.Text = $"已更新 {DateTime.Now:HH:mm:ss}";
            RefreshAllViews();
        }
        catch (Exception ex)
        {
            TopStatusHint.Text = "刷新失败：" + PathSecurity.RedactSecrets(ex.Message);
            if (!silentIfFast) MessageBox.Show(ex.Message, "刷新状态异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnProbeAll.IsEnabled = true;
        }
    }

    // ─── Core View Refresh ───────────────────────────────────────────
    private void RefreshAllViews()
    {
        var s = _service.Settings;
        DemoBannerBadge.Visibility = s.DemoModeEnabled ? Visibility.Visible : Visibility.Collapsed;
        EmergencyBadge.Visibility = s.EmergencyStopActive ? Visibility.Visible : Visibility.Collapsed;
        BtnTogglePause.Content = s.DispatchPaused ? "恢复" : "暂停";
        BtnEmergencyStop.Content = s.EmergencyStopActive ? "解除急停" : "急停";
        TxtRootsInfo.Text = $"数据目录：{s.ManagedDataRoot}  ·  托管工作区：{s.ManagedWorkspacesRoot}";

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
        else _selectedProjectId = null;

        var projTasks = _selectedProjectId is null ? [] : _service.Store.ListTasks(_selectedProjectId, includeDemo: s.DemoModeEnabled);
        var prevTask = (CmbCockpitTask.SelectedItem as TaskRecord)?.TaskId;
        CmbCockpitTask.ItemsSource = projTasks;
        CmbCockpitTask.DisplayMemberPath = "Title";
        CmbCockpitTask.SelectedItem = projTasks.FirstOrDefault(t => t.TaskId == prevTask);
        _isInitializing = false;

        // Projects list in Settings
        ProjectsList.ItemsSource = projects.Select(p => new
        {
            p.Name,
            p.RootPath,
            GitBadge = !p.IsGitRepo ? "非 Git" : p.IsDirty ? "Git (有未提交)" : "Git (干净)",
            BranchHead = p.IsGitRepo ? $"{p.Branch ?? "detached"} @ {(p.HeadSha is { Length: >= 7 } ? p.HeadSha[..7] : p.HeadSha)}" : "-"
        }).ToList();

        // 4-Column Kanban Board
        BindKanban(projTasks);

        // Stage Pipeline indicator in left column
        UpdateStagePipeline(projTasks);

        // Adapters Matrix in Settings
        AdaptersList.ItemsSource = _lastDiscoveries.Select(d => new
        {
            d.DisplayName,
            d.Protocol,
            ConnectionState = ToFriendlyConnZh(d.ConnectionState),
            Version = d.Version ?? "-",
            Summary = d.BlockerReason is null ? d.Evidence : $"{d.BlockerReason}"
        }).ToList();

        // Quota & Pricing View
        PricingList.ItemsSource = PricingCatalog.GetAll();
        var allQ = _service.Store.ListQuotas(includeDemo: false);
        var q5 = allQ.FirstOrDefault(q => q.AccountId == "acc-codex-local" && q.LimitId.Contains("primary"));
        var q7 = allQ.FirstOrDefault(q => q.AccountId == "acc-codex-local" && q.LimitId.Contains("secondary"));
        TxtQuotaCodex5h.Text = q5?.Remaining is double r5 ? $"剩 {r5:0}%" : "未知";
        BarCodex5h.Value = q5?.Remaining ?? 0;
        BarCodex5h.Foreground = QuotaColor(q5?.Remaining);
        TxtQuotaCodex5h.Foreground = QuotaColor(q5?.Remaining);
        TxtQuotaCodex5hReset.Text = q5?.ResetAtUtc is DateTimeOffset rs5 ? $"重置：{rs5.ToLocalTime():MM-dd HH:mm}" : "重置时间：未知";
        TxtQuotaCodex7d.Text = q7?.Remaining is double r7 ? $"剩 {r7:0}%" : "未知";
        BarCodex7d.Value = q7?.Remaining ?? 0;
        BarCodex7d.Foreground = QuotaColor(q7?.Remaining);
        TxtQuotaCodex7d.Foreground = QuotaColor(q7?.Remaining);
        TxtQuotaCodex7dReset.Text = q7?.ResetAtUtc is DateTimeOffset rs7 ? $"重置：{rs7.ToLocalTime():MM-dd HH:mm}" : "重置时间：未知";

        RefreshRosterAndHeader();
        RefreshLiveFeedAndWaiting();
    }

    private void RefreshBoardOnly()
    {
        if (_selectedProjectId is null) return;
        var projTasks = _service.Store.ListTasks(_selectedProjectId, includeDemo: _service.Settings.DemoModeEnabled);
        BindKanban(projTasks);
        UpdateStagePipeline(projTasks);
    }

    private void BindKanban(List<TaskRecord> projTasks)
    {
        ColTodo.ItemsSource = projTasks.Where(t => t.State is TaskState.Draft or TaskState.Ready or TaskState.Queued or TaskState.ChangesRequested or TaskState.WaitingBudget).Select(t => new KanbanVm(t)).ToList();
        ColRunning.ItemsSource = projTasks.Where(t => t.State is TaskState.Claimed or TaskState.Running or TaskState.WaitingInput or TaskState.Blocked).Select(t => new KanbanVm(t)).ToList();
        ColReview.ItemsSource = projTasks.Where(t => t.State is TaskState.Submitted or TaskState.Reviewing).Select(t => new KanbanVm(t)).ToList();
        ColDone.ItemsSource = projTasks.Where(t => t.State is TaskState.Accepted or TaskState.MergePending or TaskState.Merged or TaskState.Published).Select(t => new KanbanVm(t)).ToList();
        // P1.4 fix: never hide Failed / Cancelled / Superseded / InterruptedUnknown!
        var archived = projTasks.Where(t => t.State is TaskState.Failed or TaskState.Cancelled or TaskState.Superseded or TaskState.InterruptedUnknown).Select(t => new KanbanVm(t)).ToList();
        ColArchived.ItemsSource = archived;
        TxtArchivedHeader.Text = $"异常 / 中断 / 已归档 ({archived.Count})";
        ArchivedTasksPanel.Visibility = archived.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRosterAndHeader()
    {
        var s = _service.Settings;
        var quotas = _service.Store.ListQuotas(includeDemo: s.DemoModeEnabled);
        var codex5h = quotas.FirstOrDefault(q => q.AccountId == "acc-codex-local" && q.LimitId.Contains("primary"));

        var pills = new List<object>();
        var roster = new List<object>();

        foreach (var adapter in _registry.ListAll(s.DemoModeEnabled))
        {
            if (adapter.AdapterId is "antigravity-acp" or "opencode-acp") continue; // keep roster crisp; full matrix in Settings
            var disc = _lastDiscoveries.FirstOrDefault(d => d.AdapterId == adapter.AdapterId);
            var st = disc?.ConnectionState ?? (adapter.IsDemo ? ConnectionState.Connected : ConnectionState.Unknown);
            var shortName = FeedbackExtractor.ShortAgentName($"agent-{adapter.HarnessId}");
            var dotColor = st switch
            {
                ConnectionState.Connected when adapter.AdapterId == "trae-acp" => Color.FromRgb(245, 166, 35),
                ConnectionState.Connected when adapter.AdapterId == "dsh-acp" => Color.FromRgb(245, 166, 35),
                ConnectionState.Connected => Color.FromRgb(52, 199, 89),
                ConnectionState.InstalledNotLoggedIn => Color.FromRgb(245, 166, 35),
                ConnectionState.ProcessDetectedUnknown => Color.FromRgb(245, 166, 35),
                _ => Color.FromRgb(100, 116, 139)
            };
            var dotBrush = new SolidColorBrush(dotColor);

            string subLine = adapter.AdapterId switch
            {
                "codex-rpc" => codex5h?.Remaining is double r ? $"5h 剩 {r:0}% · gpt-6.2-sol" : "gpt-6.2-sol · 官方 RPC",
                "workbuddy-acp" => st == ConnectionState.Connected ? "在线 · kimi-k3.2-flash" : "点开输入 /login 登录",
                "dsh-acp" => st == ConnectionState.Connected ? "ACP 连通 · Key/余额待修" : "DSH ACP",
                "trae-acp" => st == ConnectionState.Connected ? "已登录 · 权益受限提示" : ToFriendlyConnZh(st),
                "doubao-manual" => "无本地接口 · 仅桌面",
                "mock" => "零额度演示模拟器",
                _ => ToFriendlyConnZh(st)
            };

            if (!adapter.IsDemo && adapter.AdapterId is "codex-rpc" or "workbuddy-acp" or "dsh-acp" or "trae-acp")
            {
                var pillLabel = adapter.AdapterId == "codex-rpc" && codex5h?.Remaining is double cr
                    ? $"{shortName} {cr:0}%"
                    : shortName;
                pills.Add(new { Label = pillLabel, DotBrush = dotBrush, Tooltip = $"{adapter.DisplayName}: {ToFriendlyConnZh(st)}" });
            }

            var isSel = string.Equals(adapter.AdapterId, _activeAdapterId, StringComparison.OrdinalIgnoreCase);
            var avatarHex = adapter.HarnessId switch
            {
                "codex" => Color.FromRgb(16, 163, 127),
                "workbuddy" => Color.FromRgb(99, 102, 241),
                "dsh" => Color.FromRgb(59, 130, 246),
                "trae" => Color.FromRgb(217, 119, 6),
                "doubao" => Color.FromRgb(100, 116, 139),
                _ => Color.FromRgb(139, 92, 246)
            };

            double barVal = 0;
            var barVis = Visibility.Collapsed;
            Brush barBrush = Brushes.Transparent;
            if (adapter.AdapterId == "codex-rpc" && codex5h?.Remaining is double cv)
            {
                barVal = cv; barVis = Visibility.Visible; barBrush = QuotaColor(cv);
            }
            else if (adapter.AdapterId == "workbuddy-acp" && st == ConnectionState.Connected)
            {
                barVal = 100; barVis = Visibility.Visible; barBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            }
            roster.Add(new
            {
                adapter.AdapterId,
                ShortName = shortName,
                Initials = shortName.Length >= 2 ? shortName[..2].ToUpperInvariant() : shortName.ToUpperInvariant(),
                SubLine = subLine,
                DotBrush = dotBrush,
                AvatarBg = new SolidColorBrush(avatarHex),
                CardBg = isSel ? new SolidColorBrush(Color.FromRgb(30, 35, 54)) : new SolidColorBrush(Color.FromRgb(18, 21, 30)),
                CardBorder = isSel ? new SolidColorBrush(Color.FromRgb(99, 102, 241)) : new SolidColorBrush(Color.FromRgb(32, 37, 52)),
                CardBorderThick = isSel ? new Thickness(3, 1, 1, 1) : new Thickness(1),
                BarValue = barVal,
                BarBrush = barBrush,
                BarVisibility = barVis
            });
        }

        TopHealthPills.ItemsSource = pills;
        TeamRosterControl.ItemsSource = roster;

        // Active header + smart quota alert + login button
        var cur = _registry.Get(_activeAdapterId);
        var curDisc = cur is null ? null : _lastDiscoveries.FirstOrDefault(d => d.AdapterId == cur.AdapterId);
        if (cur is not null)
        {
            var proj = _selectedProjectId is null ? null : _service.Store.GetProject(_selectedProjectId);
            var task = CmbCockpitTask.SelectedItem as TaskRecord;
            var friendlyState = curDisc is null ? "探测中…" : ToFriendlyConnZh(curDisc.ConnectionState);
            TxtActiveStatusInline.Text = $"{friendlyState} · {(proj is null ? "尚未选项目" : proj.Name)}";

            BtnOpenLoginTerminal.Visibility = cur is AcpGenericAdapter acp && !string.IsNullOrWhiteSpace(acp.LoginCommand)
                ? Visibility.Visible : Visibility.Collapsed;
            BtnOpenLoginTerminal.Content = curDisc?.ConnectionState == ConnectionState.InstalledNotLoggedIn ? "打开登录终端" : "重新登录";

            var poolCount = _registry.SessionPool.GetStats().Count;
            var poolTag = poolCount > 0 ? $" · 长驻会话：已预热 {poolCount} 个" : "";
            TxtPreflightBar.Text = $"工作目录：{proj?.RootPath ?? "未注册"} · 任务范围：{task?.ScopeFilesJson ?? "整个项目"} · 协议：{cur.Protocol}{poolTag}";

            if (cur.AdapterId == "codex-rpc" && codex5h?.Remaining is double rem && rem <= 15)
            {
                QuotaAlertCard.Visibility = Visibility.Visible;
                TxtQuotaAlert.Text = $"⚠ Codex 5h 额度仅剩 {rem:0}%。日常讨论或大段评审建议切到 WorkBuddy 的免费模型 hy4.1-flash（x0.00 credits）！";
            }
            else if (cur.AdapterId == "trae-acp")
            {
                QuotaAlertCard.Visibility = Visibility.Visible;
                TxtQuotaAlert.Text = "提示：TRAE 已登录，但非会员账号会被服务端拦截 CLI 调用（code=1005）。可先用 WorkBuddy / DSH 协作。";
            }
            else if (cur.AdapterId == "dsh-acp")
            {
                QuotaAlertCard.Visibility = Visibility.Visible;
                TxtQuotaAlert.Text = "提示：DSH 的 desktop profile（Gemini-4-Helium）由桌面客户端独占；独立的 acp profile 未安装 Gemini 插件，自带的 DeepSeek Key 失效且账户余额为 0。请切到 WorkBuddy (hy4.1-flash 免费 / kimi-k3.2-flash) 或将 Synapse Bridge MCP 接入 DSH 桌面端。";
            }
            else if (cur.AdapterId == "doubao-manual")
            {
                QuotaAlertCard.Visibility = Visibility.Visible;
                TxtQuotaAlert.Text = "提示：豆包桌面版无本地程序化接口，Synapse 不伪装自动发送。可手动复制内容去豆包交流。";
            }
            else
            {
                QuotaAlertCard.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void UpdateStagePipeline(List<TaskRecord> tasks)
    {
        bool hasAny = tasks.Count > 0;
        bool hasRunning = tasks.Any(t => t.State is TaskState.Claimed or TaskState.Running);
        bool hasReview = tasks.Any(t => t.State is TaskState.Submitted or TaskState.Reviewing);
        bool hasDone = tasks.Any(t => t.State is TaskState.Accepted or TaskState.Merged or TaskState.Published);

        int current = hasDone ? 3 : hasReview ? 2 : hasRunning ? 1 : hasAny ? 0 : -1;
        string[] labels = ["① 提需求 / 建任务", "② AI 并行执行", "③ 独立审查与反馈", "④ 董事长最终验收"];
        var list = new List<object>();
        for (int i = 0; i < labels.Length; i++)
        {
            var color = i < current ? Color.FromRgb(52, 199, 89)
                : i == current ? Color.FromRgb(96, 165, 250)
                : Color.FromRgb(71, 85, 105);
            list.Add(new
            {
                Label = labels[i],
                DotBrush = new SolidColorBrush(color),
                TextBrush = new SolidColorBrush(i <= current ? Color.FromRgb(226, 232, 240) : Color.FromRgb(100, 116, 139)),
                FontWeight = i == current ? FontWeights.SemiBold : FontWeights.Normal
            });
        }
        StagePipelineControl.ItemsSource = list;
    }

    private void RefreshLiveFeedAndWaiting()
    {
        var s = _service.Settings;
        var pending = _service.Store.ListDecisions(status: DecisionStatus.Pending, includeDemo: s.DemoModeEnabled)
            .Select(d => new DecisionVm(d)).ToList();
        TxtWaitingHeader.Text = $"等你处理 ({pending.Count})";
        WaitingEmptyCard.Visibility = pending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        WaitingCardsControl.ItemsSource = pending;

        if (_selectedProjectId is null)
        {
            FeedItemsControl.ItemsSource = null;
            RightDigestControl.ItemsSource = null;
            EmptyWorkspaceHint.Visibility = Visibility.Visible;
            return;
        }

        var allMsgs = _service.Store.ListMessages(_selectedProjectId, null, 0, 150);
        var recentFeed = _service.Store.ListRecentMessages(
            _selectedProjectId,
            string.IsNullOrEmpty(_currentChannel) ? null : [_currentChannel],
            limit: 60);

        FeedItemsControl.ItemsSource = recentFeed.OrderByDescending(x => x.Seq).Select(x => new
        {
            TimeLocal = x.Message.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm"),
            ChannelZh = ChannelToZh(x.Message.Channel),
            Headline = FeedbackExtractor.TranslateChannelToHumanZh(x.Message.Channel, x.Message.SenderId),
            x.Message.Body
        }).ToList();

        var latestAll = _service.Store.ListRecentMessages(_selectedProjectId, limit: 5);
        RightDigestControl.ItemsSource = latestAll.OrderByDescending(x => x.Seq).Select(x => new
        {
            TimeShort = x.Message.CreatedAtUtc.ToLocalTime().ToString("HH:mm"),
            Headline = FeedbackExtractor.TranslateChannelToHumanZh(x.Message.Channel, x.Message.SenderId),
            Preview = FeedbackExtractor.StripMarkdownLight(x.Message.Body)
        }).ToList();

        StatusFooterRight.Text = $"实时同步 {DateTime.Now:HH:mm:ss}";
    }

    private void LoadWorkspaceMessages()
    {
        _chatBubbles.Clear();
        // P1.1 fix: always clear previous project's reply context on project switch/reload!
        _lastAiReplyText = null;
        _lastAiSender = null;
        _lastAiProjectId = null;
        if (_selectedProjectId is null)
        {
            EmptyWorkspaceHint.Visibility = Visibility.Visible;
            return;
        }

        // S05 fix: SQL-level filtered recent query (newest 40 matching messages!)
        string? agentFilter = null;
        if (_filterToActiveAgent && _registry.Get(_activeAdapterId) is IHarnessAdapter cur)
            agentFilter = $"agent-{cur.HarnessId}";

        var msgs = _service.Store.ListRecentMessages(_selectedProjectId, ["cockpit", "review", "handoff"], agentFilter, limit: 40);

        EmptyWorkspaceHint.Visibility = msgs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (_, m) in msgs)
        {
            var isUser = m.SenderId == "董事长";
            var vm = CreateBubbleVm(isUser, m.MessageId, m.SenderId, ChannelToZh(m.Channel), m.Body, m.CreatedAtUtc.ToLocalTime());
            _chatBubbles.Add(vm);
            if (!isUser && m.Channel == "cockpit" && RunActivity.IsIncomplete(m.Body))
            {
                _lastAiReplyText = _lastAiSender = _lastAiProjectId = null;
                vm.FeedbackChips.Clear();
                continue;
            }
            if (!isUser) { _lastAiReplyText = m.Body; _lastAiSender = m.SenderId; _lastAiProjectId = m.ProjectId; }
        }
        if (_streamBubble is not null && ViewingRun())
        {
            _lastAiReplyText = _lastAiSender = _lastAiProjectId = null;
            EmptyWorkspaceHint.Visibility = Visibility.Collapsed;
            _chatBubbles.Add(_streamBubble);
        }
        CockpitChatScroll.ScrollToEnd();
    }

    // ─── Real Streaming Execution ────────────────────────────────────
    private void BtnQuickPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string text)
        {
            TxtCockpitPrompt.Text = text;
            TxtCockpitPrompt.Focus();
            TxtCockpitPrompt.CaretIndex = text.Length;
        }
    }

    private async void TxtCockpitPrompt_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            await ExecuteCockpitSendAsync();
        }
    }

    private async void BtnCockpitSend_Click(object sender, RoutedEventArgs e) => await ExecuteCockpitSendAsync();

    private async Task ExecuteCockpitSendAsync()
    {
        if (!_activeRuns.IsEmpty) { MessageBox.Show("当前已有正在执行的任务，请等待完成或点击「停止」。", "提示"); return; }
        if (_service.Settings.EmergencyStopActive) { MessageBox.Show("急停已激活，请先解除急停。", "安全阻断"); return; }
        var adapter = _registry.Get(_activeAdapterId);
        if (adapter is null) return;
        // S04 fix: never silently fall back to Environment.CurrentDirectory!
        var proj = _selectedProjectId is null ? null : _service.Store.GetProject(_selectedProjectId);
        if (proj is null) { MessageBox.Show("请先注册并选择一个具体项目，再向 AI 派发任务（安全策略禁止默认访问系统当前目录）。", "需要选择项目"); return; }

        var prompt = TxtCockpitPrompt.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;

        var model = CmbCockpitModel.Text?.Trim();
        var effort = (CmbCockpitEffort.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var readOnly = (CmbCockpitSandbox.SelectedItem as ComboBoxItem)?.Content?.ToString() != "工作区写入";
        var task = CmbCockpitTask.SelectedItem as TaskRecord;
        var agentId = $"agent-{adapter.HarnessId}";
        var shortName = FeedbackExtractor.ShortAgentName(agentId);

        // S04 fix: route writes into the task's actual isolated workspace (NEVER mutate dirty source RootPath!)
        string workspacePath = proj.RootPath;
        if (task is not null)
        {
            var wsInfo = _service.EnsureTaskWorkspace(task.TaskId);
            workspacePath = wsInfo.WorkspacePath;
        }
        else if (!readOnly)
        {
            MessageBox.Show("「工作区写入」模式必须先在「模型 / 高级设置」中关联一个任务（自动分配隔离 Git Worktree / 快照），以保护原项目。", "隔离保护");
            return;
        }

        EmptyWorkspaceHint.Visibility = Visibility.Collapsed;
        TxtCockpitPrompt.Clear();
        _chatBubbles.Add(CreateBubbleVm(true, $"u-{Guid.NewGuid():N}", "你", $"{shortName} · {model ?? "default"}", prompt, DateTimeOffset.Now));
        var aiBubble = CreateBubbleVm(false, $"a-{Guid.NewGuid():N}", agentId, $"{model ?? "default"} · {(readOnly ? "只读" : "可写")}", "等待连接和回复…", DateTimeOffset.Now);
        _chatBubbles.Add(aiBubble);
        CockpitChatScroll.ScrollToEnd();

        _service.PostMessage(proj.ProjectId, "cockpit", "董事长", prompt, recipientId: agentId, taskId: task?.TaskId, source: "workspace-ui", isDemo: adapter.IsDemo);

        var runId = $"run-{Guid.NewGuid().ToString("N")[..8]}";
        var runCts = new CancellationTokenSource();
        _activeRuns[runId] = runCts;
        BtnCockpitSend.IsEnabled = false;
        BtnCockpitCancel.IsEnabled = true;
        TxtCockpitRunStatus.Text = $"正在等待 {shortName} 回复…";

        var activity = _activity = new RunActivity(runId);
        _lastAiReplyText = _lastAiSender = _lastAiProjectId = null;
        _runProjectId = proj.ProjectId;
        _runLabel = shortName;
        _runAgentId = agentId;
        _streamBubble = aiBubble;
        TxtActivityContext.Text = $"{proj.Name} · {shortName} · {model ?? "default"} · {(readOnly ? "只读" : "隔离工作区")} · {runId}";
        RunActivityPanel.Visibility = Visibility.Visible;
        RefreshRunActivity();
        _activityTimer.Start();
        try
        {
            _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
            var req = new AdapterTaskRequest(
                proj.ProjectId, task?.TaskId ?? $"adhoc-{Guid.NewGuid().ToString("N")[..6]}",
                runId, agentId, workspacePath, prompt, ov,
                ModelName: string.IsNullOrWhiteSpace(model) || model == "default" ? null : model,
                ReadOnlySandbox: readOnly, ReasoningEffort: effort);

            var res = await adapter.RunTaskAsync(req, async ev =>
            {
                if (ev.RunId != runId || ev.ProjectId != proj.ProjectId) return;
                _service.Store.AppendEvent(ev);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (activity.Observe(ev))
                    {
                        aiBubble.Content = activity.Reply;
                        if (ViewingRun()) CockpitChatScroll.ScrollToEnd();
                    }
                    if (ev.Kind != EventKind.MessageDelta) RefreshRunActivity();
                });
            }, runCts.Token);

            var finalText = activity.Finish(res);
            aiBubble.Content = finalText;
            if (res.Succeeded) aiBubble.RefreshFeedbackChips(finalText);
            if (ViewingRun())
            {
                _lastAiReplyText = res.Succeeded ? finalText : null;
                _lastAiSender = res.Succeeded ? agentId : null;
                _lastAiProjectId = res.Succeeded ? proj.ProjectId : null;
            }

            if (!res.Succeeded && (
                res.Summary.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                res.Summary.Contains("Authentication required", StringComparison.OrdinalIgnoreCase) ||
                res.Summary.Contains("Authentication Fails", StringComparison.OrdinalIgnoreCase) ||
                res.Summary.Contains("Insufficient Balance", StringComparison.OrdinalIgnoreCase)))
            {
                var isBal = res.Summary.Contains("Insufficient Balance", StringComparison.OrdinalIgnoreCase);
                var exAgent = _service.Store.GetAgent(agentId);
                if (exAgent is not null)
                    _service.Store.UpsertAgent(exAgent with
                    {
                        ConnectionState = ConnectionState.InstalledNotLoggedIn,
                        StatusDetail = isBal ? "余额不足（Insufficient Balance），请切换模型或充值。" : "认证失效（401），请重新登录或切换有效账号。"
                    });
            }

            _service.PostMessage(proj.ProjectId, "cockpit", agentId, aiBubble.Content, recipientId: "董事长", taskId: task?.TaskId, source: adapter.AdapterId, isDemo: adapter.IsDemo);

            TxtCockpitRunStatus.Text = $"{shortName} · {DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested)
        {
            aiBubble.Content = activity.Finish(new(false, null, null, "本次运行已取消", "cancelled"));
            TxtCockpitRunStatus.Text = "运行已取消";
        }
        catch (Exception ex)
        {
            var reason = PathSecurity.RedactSecrets(ex.Message);
            aiBubble.Content = activity.Ended ? aiBubble.Content + $"\n\n**保存结果异常**　{reason}"
                : activity.Finish(new(false, null, null, reason, "exception"));
            TxtCockpitRunStatus.Text = "运行异常";
        }
        finally
        {
            _activityTimer.Stop();
            RefreshRunActivity();
            _streamBubble = null;
            _activeRuns.TryRemove(runId, out _);
            runCts.Dispose();
            BtnCockpitSend.IsEnabled = true;
            BtnCockpitCancel.IsEnabled = false;
            RefreshAllViews();
        }
    }

    private void BtnCockpitCancel_Click(object sender, RoutedEventArgs e)
    {
        _activity?.StopRequested();
        RefreshRunActivity();
        foreach (var kv in _activeRuns) { try { kv.Value.Cancel(); } catch { } }
        TxtCockpitRunStatus.Text = "正在停止当前 AI 任务…";
    }

    // ─── Two-Way Feedback Actions ────────────────────────────────────
    private void BtnChipToTask_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || sender is not Button b || b.Tag is not string summary) return;
        _service.CreateTask(_selectedProjectId, summary.Length > 40 ? summary[..40] + "…" : summary, summary, "完成并通过测试与审查", budgetCap: 1, isDemo: _service.Settings.DemoModeEnabled);
        TxtCockpitRunStatus.Text = "✓ 已转化为看板任务！可去「任务看板」查看";
    }

    private void BtnSyncDiscussionMd_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) { MessageBox.Show("请先选择项目。", "提示"); return; }
        var proj = _service.Store.GetProject(_selectedProjectId);
        if (proj is null) return;
        var mdPath = Path.Combine(proj.RootPath, "DISCUSSION.md");
        if (!File.Exists(mdPath))
        {
            MessageBox.Show($"未在项目根目录找到 DISCUSSION.md：\n{mdPath}", "提示");
            return;
        }
        var raw = File.ReadAllText(mdPath, Encoding.UTF8);
        var sections = raw.Split("\n### ", StringSplitOptions.RemoveEmptyEntries).Skip(1);
        int added = 0;
        foreach (var sec in sections)
        {
            var lines = sec.Split('\n', 2);
            var header = lines[0].Trim();
            var body = lines.Length > 1 ? lines[1].Trim() : "";
            var r = _service.PostMessage(proj.ProjectId, "discussion", "board-md",
                $"**{header}**\n{body}", source: "discussion-md", isDemo: proj.IsDemo);
            if (r.Sent) added++;
        }
        RefreshLiveFeedAndWaiting();
        TxtCockpitRunStatus.Text = added > 0 ? $"✓ 已从 DISCUSSION.md 同步 {added} 条讨论记录" : "DISCUSSION.md 已是最新";
    }

    private void BtnCopyLastReply_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastAiReplyText)) { Clipboard.SetText(_lastAiReplyText); TxtCockpitRunStatus.Text = "已复制回复"; }
    }

    private async void BtnHandoffLastReply_Click(object sender, RoutedEventArgs e)
    {
        // P1.1 fix: ensure reply belongs to currently selected project!
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText) || !string.Equals(_lastAiProjectId, _selectedProjectId, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("当前项目暂无可转交的 AI 回复。", "提示");
            return;
        }
        var sourceName = FeedbackExtractor.ShortAgentName(_lastAiSender ?? "ai");
        _service.PostMessage(_selectedProjectId, "handoff", _lastAiSender ?? "ai", _lastAiReplyText, source: "workspace-handoff", isDemo: _service.Settings.DemoModeEnabled);
        // Smart handoff: jump straight to peer AI with independent review prompt pre-filled!
        var targetAdapter = _activeAdapterId == "workbuddy-acp" ? "codex-rpc" : "workbuddy-acp";
        await SelectAdapterAsync(targetAdapter);
        var targetName = FeedbackExtractor.ShortAgentName(_registry.Get(targetAdapter)?.HarnessId is string h ? $"agent-{h}" : "ai");
        TxtCockpitPrompt.Text = $"请作为独立审查员复核以下来自 {sourceName} 的反馈，指出是否赞同、遗漏的风险，并给出可执行建议：\n\n{_lastAiReplyText}";
        TxtCockpitRunStatus.Text = $"✓ 已记入任务交接并切换到 {targetName}，确认后点发送即可复核";
        RefreshLiveFeedAndWaiting();
    }

    private void BtnTaskFromLastReply_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText) || !string.Equals(_lastAiProjectId, _selectedProjectId, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("当前项目暂无可采纳的 AI 回复。", "提示");
            return;
        }
        _service.CreateTask(_selectedProjectId, $"跟进 {FeedbackExtractor.ShortAgentName(_lastAiSender ?? "AI")} 建议 ({DateTime.Now:HH:mm})", _lastAiReplyText, "完成修改并通过独立审查", budgetCap: 1, isDemo: _service.Settings.DemoModeEnabled);
        TxtCockpitRunStatus.Text = "✓ 已创建任务并加入「任务看板」";
    }

    private void BtnSaveReplyToKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText) || !string.Equals(_lastAiProjectId, _selectedProjectId, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("当前项目暂无可记录的 AI 回复。", "提示");
            return;
        }
        _service.RecordKnowledge(_selectedProjectId, "decision", $"{FeedbackExtractor.ShortAgentName(_lastAiSender ?? "AI")} 协作结论", _lastAiReplyText, "synapse-workspace", _lastAiSender ?? "ai");
        TxtCockpitRunStatus.Text = "✓ 已存为项目决策（DECISIONS.md）";
    }

    // ─── Inline Decisions & Kanban Card Buttons ──────────────────────
    private void BtnInlineApprove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id) _service.ResolveDecisionAsHuman(id, true, "工作台快速验收通过");
    }

    private void BtnInlineReject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id) _service.ResolveDecisionAsHuman(id, false, "工作台退回修改");
    }

    private void BtnCardWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tid) return;
        try
        {
            var res = _service.EnsureTaskWorkspace(tid);
            MessageBox.Show($"已就绪：{res.Note}\n{res.WorkspacePath}", "隔离工作区");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "创建工作区失败"); }
    }

    private void BtnCardOpenInWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tid) return;
        var t = _service.Store.GetTask(tid);
        if (t is null) return;
        CmbCockpitTask.SelectedItem = (CmbCockpitTask.ItemsSource as IEnumerable<TaskRecord>)?.FirstOrDefault(x => x.TaskId == tid);
        TxtCockpitPrompt.Text = $"请跟进任务「{t.Title}」：{t.Goal}\n完成后请汇报进度与风险。";
        SwitchView("workspace");
    }

    private void BtnCardAccept_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tid) return;
        var t = _service.Store.GetTask(tid);
        if (t is null) return;
        if (!TaskStateMachine.CanTransition(t.State, TaskState.Accepted))
        {
            MessageBox.Show($"当前状态「{TaskStateMachine.ToDisplayZh(t.State)}」尚不能直接验收（需先提交并通过审查）。", "状态守卫");
            return;
        }
        _service.TransitionTaskAsHuman(tid, TaskState.Accepted, "看板手动验收通过");
    }

    private void BtnCardRequeue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tid) return;
        _service.TransitionTaskAsHuman(tid, TaskState.Queued, "人工从异常/归档重新入队");
    }

    // ─── Login Terminals (Full Path!) ────────────────────────────────
    private void BtnOpenLoginTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (_registry.Get(_activeAdapterId) is AcpGenericAdapter acp) LaunchLoginTerminal(acp);
    }

    private void BtnLoginSpecific_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cmd && _registry.Get(cmd == "codebuddy" ? "workbuddy-acp" : "trae-acp") is AcpGenericAdapter acp)
            LaunchLoginTerminal(acp);
    }

    private void LaunchLoginTerminal(AcpGenericAdapter acp)
    {
        _service.Settings.AdapterPathOverrides.TryGetValue(acp.AdapterId, out var ov);
        var fullPath = acp.DiscoverExecutable(ov);
        if (string.IsNullOrEmpty(fullPath)) { MessageBox.Show($"未找到 {acp.DisplayName} 可执行文件。", "提示"); return; }
        var hint = acp.HarnessId == "workbuddy" ? "codebuddy（进入后输入 /login 回车登录）" : "traecli";
        var proc = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Arguments = $"-NoExit -Command \"Write-Host '请在下方完成 {hint}，完成后关闭窗口并回到 Synapse 点刷新状态。' -ForegroundColor Cyan; & '{fullPath.Replace("'", "''")}'\""
        });
        // Auto-evict stale warm session & auto-reprobe when the user closes the login terminal!
        _registry.SessionPool.EvictAdapter(acp.AdapterId);
        if (proc is not null)
        {
            TxtCockpitRunStatus.Text = $"已打开 {FeedbackExtractor.ShortAgentName($"agent-{acp.HarnessId}")} 官方登录终端，关闭窗口后将自动刷新状态…";
            _ = Task.Run(async () =>
            {
                try
                {
                    await proc.WaitForExitAsync();
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        await RunProbeAllAsync(silentIfFast: true);
                        TxtCockpitRunStatus.Text = $"检测到登录终端已关闭，已自动重新探测 {FeedbackExtractor.ShortAgentName($"agent-{acp.HarnessId}")} 状态";
                    });
                }
                catch { }
            });
        }
    }

    private void BtnSyncGitCommits_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) { MessageBox.Show("请先选择项目。", "提示"); return; }
        var proj = _service.Store.GetProject(_selectedProjectId);
        if (proj is null || !proj.IsGitRepo) { MessageBox.Show("当前项目不是 Git 仓库。", "提示"); return; }
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = proj.RootPath,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("log");
            psi.ArgumentList.Add("-n10");
            psi.ArgumentList.Add("--pretty=format:%h|%ai|%s");
            using var gp = Process.Start(psi)!;
            var output = gp.StandardOutput.ReadToEnd();
            gp.WaitForExit(5000);
            int added = 0;
            foreach (var ln in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                var parts = ln.Split('|', 3);
                if (parts.Length < 3) continue;
                var r = _service.PostMessage(proj.ProjectId, "cockpit", "lead",
                    $"**[Git `{parts[0]}`]** {parts[2]}\n> {parts[1]}", source: "sync-git", isDemo: proj.IsDemo);
                if (r.Sent) added++;
            }
            LoadWorkspaceMessages();
            RefreshLiveFeedAndWaiting();
            TxtCockpitRunStatus.Text = added > 0 ? $"✓ 已同步 {added} 条最新 Git 提交到工作台上下文" : "Git 提交已是最新（无新增）";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "同步失败"); }
    }

    // ─── Project, Task, Settings & Demo Helpers ──────────────────────
    private void ProjectSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _selectedProjectId = ProjectSelector.SelectedValue as string;
        RefreshAllViews();
        LoadWorkspaceMessages();
    }

    private void BtnQuickAddProject_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择项目根目录（仅只读检测 Git 状态）" };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                var p = _service.RegisterProject(Path.GetFileName(dlg.FolderName.TrimEnd('\\', '/')), dlg.FolderName);
                _selectedProjectId = p.ProjectId;
                RefreshAllViews();
                LoadWorkspaceMessages();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "注册失败"); }
        }
    }

    private void BtnBrowseProject_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择项目根目录" };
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
            TxtProjectName.Clear(); TxtProjectPath.Clear();
            RefreshAllViews();
            LoadWorkspaceMessages();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "注册失败"); }
    }

    private void BtnCreateTask_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) { MessageBox.Show("请先注册一个项目。", "提示"); return; }
        if (string.IsNullOrWhiteSpace(TxtTaskTitle.Text)) { MessageBox.Show("请输入任务标题。", "提示"); return; }
        var scope = TxtTaskScope.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _service.CreateTask(_selectedProjectId, TxtTaskTitle.Text,
            string.IsNullOrWhiteSpace(TxtTaskGoal.Text) ? TxtTaskTitle.Text : TxtTaskGoal.Text,
            "附产物 SHA-256 并通过独立审查", scopeFiles: scope, budgetCap: 1,
            isDemo: _service.Settings.DemoModeEnabled);
        TxtTaskTitle.Clear(); TxtTaskGoal.Clear(); TxtTaskScope.Clear();
    }

    private void Channel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string ch)
        {
            _currentChannel = ch;
            RefreshLiveFeedAndWaiting();
        }
    }

    private void BtnSendMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) return;
        var text = TxtMessageBody.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        _service.PostMessage(_selectedProjectId, string.IsNullOrEmpty(_currentChannel) ? "discussion" : _currentChannel, "董事长", text, source: "ui", isDemo: _service.Settings.DemoModeEnabled);
        TxtMessageBody.Clear();
    }

    private async void BtnRunDemoLoop_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.Settings.DemoModeEnabled) ChkDemoMode.IsChecked = true;
        var demoTask = _service.Store.ListTasks(includeDemo: true).FirstOrDefault(t => t.IsDemo && t.State is TaskState.Queued or TaskState.Ready);
        if (demoTask is null) { MessageBox.Show("当前没有待执行的 Demo 任务。", "提示"); return; }

        var ws = _service.EnsureTaskWorkspace(demoTask.TaskId);
        var claimed = _service.ClaimTask(demoTask.TaskId, "demo-worker", _service.Store.GetTask(demoTask.TaskId)!.Version);
        if (!claimed.Success || claimed.Task is null) return;
        _service.Store.UpdateTaskState(demoTask.TaskId, TaskState.Running, "Demo 执行中", claimed.Task.Version);

        var mock = new MockAdapter();
        var res = await mock.RunTaskAsync(
            new AdapterTaskRequest(demoTask.ProjectId, demoTask.TaskId, $"run-{Guid.NewGuid().ToString("N")[..6]}", "demo-worker", ws.WorkspacePath, demoTask.Goal, null),
            ev => { _service.Store.AppendEvent(ev); return Task.CompletedTask; });
        var artPath = Path.Combine(ws.WorkspacePath, "mock-deliverable.md");
        if (res.Succeeded && File.Exists(artPath))
        {
            _service.SubmitArtifact(demoTask.TaskId, "demo-worker", "mock-deliverable.md", PathSecurity.ComputeFileSha256(artPath), "report", new FileInfo(artPath).Length);
            _service.RequestReview(demoTask.TaskId, "demo-worker", "demo-v1");
            _service.SubmitReview(demoTask.TaskId, "demo-reviewer", true, "独立审查已完成，请点右侧「通过验收」。", ["mock-deliverable.md"]);
        }
        RefreshAllViews();
        LoadWorkspaceMessages();
    }

    private void BtnTogglePause_Click(object sender, RoutedEventArgs e) => _service.SetDispatchPaused(!_service.Settings.DispatchPaused);
    private void BtnEmergencyStop_Click(object sender, RoutedEventArgs e)
    {
        if (_service.Settings.EmergencyStopActive) _service.ClearEmergencyStop();
        else
        {
            // S04 fix: emergency stop IMMEDIATELY cancels all active managed runs!
            _activity?.StopRequested();
            RefreshRunActivity();
            int cancelled = 0;
            foreach (var kv in _activeRuns)
            {
                try { kv.Value.Cancel(); cancelled++; } catch { }
            }
            _service.TriggerEmergencyStop(cancelled > 0 ? $"用户在顶栏触发急停（已向 {cancelled} 个活跃运行发送停止信号）" : "用户在顶栏触发急停");
            TxtCockpitRunStatus.Text = cancelled > 0 ? $"⚠ 已激活急停并向 {cancelled} 个运行发送取消信号" : "⚠ 已激活急停，新派单与认领已冻结";
        }
    }

    private void ChkDemoMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _service.SetDemoMode(ChkDemoMode.IsChecked == true);
        RefreshAllViews();
        LoadWorkspaceMessages();
    }

    private void BtnOpenDataDir_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", _service.Settings.ManagedDataRoot) { UseShellExecute = true });

    private void BtnBackupDb_Click(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(_service.Settings.ManagedDataRoot, "backups", $"state-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite");
        _service.Store.BackupTo(path);
        MessageBox.Show($"已创建 SQLite 备份：\n{path}", "备份成功");
    }

    private void BtnExportKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) return;
        var p = _service.Store.GetProject(_selectedProjectId);
        if (p is null) return;
        _service.Workspaces.ExportProjectKnowledgeMarkdown(p, _service.Settings.ManagedDataRoot, _service.Store.ListKnowledge(p.ProjectId));
        MessageBox.Show("已导出 CONTEXT.md / DECISIONS.md / EXPERIMENTS.md", "导出完成");
    }

    private void BtnSaveManualQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TxtQuotaRem.Text, out var rem)) { MessageBox.Show("请输入有效数字。", "提示"); return; }
        var acc = TxtQuotaAcc.Text.Trim();
        _service.Store.UpsertQuota(new QuotaSnapshot($"q-manual-{acc}", acc, "manual", null, "manual-cap",
            QuotaKind.Calls, TxtQuotaUnit.Text.Trim(), rem, 0, rem, false, DateTimeOffset.UtcNow.AddDays(7),
            DateTimeOffset.UtcNow, QuotaSource.Manual, "manual", "用户手动记录", false));
        RefreshAllViews();
    }

    // ─── View Models & Helpers ───────────────────────────────────────
    private static CockpitBubbleVm CreateBubbleVm(bool isUser, string replyId, string sender, string tag, string content, DateTimeOffset time)
    {
        var vm = new CockpitBubbleVm
        {
            ReplyId = replyId,
            IsUser = isUser,
            HeaderText = $"{FeedbackExtractor.ShortAgentName(sender)} · {tag}",
            TimeText = time.ToString("HH:mm"),
            Content = content,
            // WorkBuddy v0.9 spec: AI replies are AIRY & BORDERLESS; user messages are sleek indigo pills!
            BubbleBg = isUser ? new SolidColorBrush(Color.FromRgb(28, 34, 62)) : Brushes.Transparent,
            BubbleBorder = isUser ? new SolidColorBrush(Color.FromRgb(67, 79, 138)) : new SolidColorBrush(Color.FromRgb(46, 54, 79)),
            BubbleThick = isUser ? new Thickness(1) : new Thickness(2, 0, 0, 0),
            BubblePad = isUser ? new Thickness(14, 10, 14, 10) : new Thickness(14, 4, 4, 6),
            HeaderFg = isUser ? new SolidColorBrush(Color.FromRgb(165, 180, 252)) : new SolidColorBrush(Color.FromRgb(110, 231, 183)),
            BubbleMargin = isUser ? new Thickness(90, 6, 0, 10) : new Thickness(2, 6, 30, 14)
        };
        if (!isUser) vm.RefreshFeedbackChips(content);
        return vm;
    }

    private static Brush QuotaColor(double? remaining) => remaining switch
    {
        <= 15 => new SolidColorBrush(Color.FromRgb(248, 113, 113)),
        <= 45 => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
        _ => new SolidColorBrush(Color.FromRgb(52, 211, 153))
    };

    private static string ChannelToZh(string ch) => ch.ToLowerInvariant() switch
    {
        "review" => "评审意见",
        "handoff" => "任务交接",
        "decisions" => "决策提案",
        "cockpit" => "工作台",
        _ => "自由讨论"
    };

    private static string ToFriendlyConnZh(ConnectionState s) => s switch
    {
        ConnectionState.Connected => "在线可用",
        ConnectionState.InstalledNotLoggedIn => "待登录",
        ConnectionState.NotInstalled => "未安装 CLI",
        ConnectionState.UnsupportedInterface => "无本地接口",
        ConnectionState.ProcessDetectedUnknown => "桌面运行中·未知",
        _ => "待探测"
    };

    private sealed class CockpitBubbleVm : System.ComponentModel.INotifyPropertyChanged
    {
        private string _content = "";
        public string ReplyId { get; init; } = "";
        public bool IsUser { get; init; }
        public string HeaderText { get; init; } = "";
        public string TimeText { get; init; } = "";
        public string Content { get => _content; set { _content = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Content))); } }
        public Brush BubbleBg { get; init; } = Brushes.Transparent;
        public Brush BubbleBorder { get; init; } = Brushes.Transparent;
        public Thickness BubbleThick { get; init; } = new(1);
        public Thickness BubblePad { get; init; } = new(12, 8, 12, 8);
        public Brush HeaderFg { get; init; } = Brushes.White;
        public Thickness BubbleMargin { get; init; }
        public ObservableCollection<ChipVm> FeedbackChips { get; } = [];

        public void RefreshFeedbackChips(string text)
        {
            FeedbackChips.Clear();
            if (IsUser) return;
            foreach (var f in FeedbackExtractor.Extract(ReplyId, text).Take(3))
            {
                var (badge, color) = f.Kind switch
                {
                    FeedbackKind.Risk => ("风险", Color.FromRgb(252, 165, 165)),
                    FeedbackKind.Collaboration => ("协作", Color.FromRgb(147, 197, 253)),
                    _ => ("建议", Color.FromRgb(134, 239, 172))
                };
                FeedbackChips.Add(new ChipVm(badge, new SolidColorBrush(color), f.Summary, f.Summary));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record ChipVm(string Badge, Brush BadgeFg, string ShortText, string Summary);

    private sealed record KanbanVm(TaskRecord Raw)
    {
        public string TaskId => Raw.TaskId;
        public string Title => Raw.Title;
        public string StateZh => TaskStateMachine.ToDisplayZh(Raw.State);
        public string OwnerShort => Raw.AssignedAgentId is null ? "未分配" : FeedbackExtractor.ShortAgentName(Raw.AssignedAgentId);
        public string Reason => Raw.StateReason ?? Raw.Goal;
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
        public string Title => Raw.Title;
        public string Detail => Raw.Detail;
    }
}
