using System.Collections.ObjectModel;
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
    private readonly ObservableCollection<CockpitBubbleVm> _cockpitMessages = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _cachedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _syncTimer;

    private string? _selectedProjectId;
    private string _currentChannel = "discussion";
    private bool _isInitializing = true;
    private CancellationTokenSource? _activeRunCts;
    private string? _lastAiReplyText;
    private string? _lastAiSender;

    public MainWindow()
    {
        InitializeComponent();
        _service = new SynapseService();
        _registry = AdapterRegistry.CreateDefault();
        CockpitMessagesControl.ItemsSource = _cockpitMessages;

        _service.StateChanged += () => Dispatcher.InvokeAsync(RefreshAllViews);
        _service.EventPublished += _ => Dispatcher.InvokeAsync(RefreshLogs);

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _syncTimer.Tick += (_, _) =>
        {
            if (_activeRunCts is null) RefreshLiveCountsAndComms();
        };

        ChkDemoMode.IsChecked = _service.Settings.DemoModeEnabled;
        _isInitializing = false;
        PopulateCockpitAdapters();
        RefreshAllViews();

        Loaded += async (_, _) =>
        {
            await RunProbeAllAsync(silentIfFast: true);
            LoadCockpitHistoryForProject();
            _syncTimer.Start();
        };
        Closed += (_, _) =>
        {
            _syncTimer.Stop();
            _activeRunCts?.Cancel();
            _service.Dispose();
        };
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        PageCockpit.Visibility = tag == "cockpit" ? Visibility.Visible : Visibility.Collapsed;
        PageOverview.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        PageProjects.Visibility = tag == "projects" ? Visibility.Visible : Visibility.Collapsed;
        PageTasks.Visibility = tag == "tasks" ? Visibility.Visible : Visibility.Collapsed;
        PageComms.Visibility = tag == "comms" ? Visibility.Visible : Visibility.Collapsed;
        PageDecisions.Visibility = tag == "decisions" ? Visibility.Visible : Visibility.Collapsed;
        PageLogs.Visibility = tag == "logs" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;

        // Highlight active nav tab
        foreach (var nb in new[] { NavCockpit, NavOverview, NavProjects, NavTasks, NavComms, NavDecisions, NavLogs, NavSettings })
        {
            var active = Equals(nb.Tag, tag);
            nb.Foreground = active
                ? new SolidColorBrush(Color.FromRgb(199, 210, 254))
                : (Brush)FindResource("TextMuted");
            nb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void PopulateCockpitAdapters()
    {
        var items = _registry.ListAll(includeDemo: _service.Settings.DemoModeEnabled)
            .Where(a => a.AdapterId is "codex-rpc" or "dsh-acp" or "workbuddy-acp" or "trae-acp" or "mock")
            .ToList();
        var prev = (CmbCockpitAdapter.SelectedItem as IHarnessAdapter)?.AdapterId;
        _isInitializing = true;
        CmbCockpitAdapter.ItemsSource = items;
        CmbCockpitAdapter.DisplayMemberPath = "DisplayName";
        CmbCockpitAdapter.SelectedItem = items.FirstOrDefault(a => a.AdapterId == prev) ?? items.FirstOrDefault();
        _isInitializing = false;
        _ = RefreshCockpitModelsAndPreflightAsync();
    }

    private async void CmbCockpitAdapter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        await RefreshCockpitModelsAndPreflightAsync();
    }

    private void CmbCockpitTask_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreflightBar();

    private async Task RefreshCockpitModelsAndPreflightAsync()
    {
        if (CmbCockpitAdapter.SelectedItem is not IHarnessAdapter adapter) return;
        if (!_cachedModels.TryGetValue(adapter.AdapterId, out var models))
        {
            _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
            models = await adapter.ListModelsAsync(ov);
            _cachedModels[adapter.AdapterId] = models;
        }

        CmbCockpitModel.ItemsSource = models;
        var preferred = adapter.AdapterId switch
        {
            "codex-rpc" => "gpt-6.2-sol",
            "workbuddy-acp" => "kimi-k3.2-flash",
            "trae-acp" => "DeepSeek-V4.1-Flash-1214",
            _ => models.FirstOrDefault() ?? "default"
        };
        CmbCockpitModel.Text = models.FirstOrDefault(m => string.Equals(m, preferred, StringComparison.OrdinalIgnoreCase)) ?? preferred;
        UpdatePreflightBar();
    }

    private void UpdatePreflightBar()
    {
        var proj = _selectedProjectId is null ? null : _service.Store.GetProject(_selectedProjectId);
        var adapter = CmbCockpitAdapter.SelectedItem as IHarnessAdapter;
        var task = CmbCockpitTask.SelectedItem as TaskRecord;
        var disc = adapter is null ? null : _lastDiscoveries.FirstOrDefault(d => d.AdapterId == adapter.AdapterId);

        var dirText = proj is null ? "未注册项目" : proj.RootPath;
        var scopeText = task is null ? "默认当前项目" : (string.IsNullOrWhiteSpace(task.ScopeFilesJson) || task.ScopeFilesJson == "[]" ? "未限制文件范围" : task.ScopeFilesJson);

        var quotaText = "未知";
        if (adapter?.HarnessId == "codex")
        {
            var q = _service.Store.ListQuotas("acc-codex-local", includeDemo: false)
                .FirstOrDefault(x => x.LimitId.Contains("primary"));
            if (q?.Remaining is double r) quotaText = $"5h 剩 {r:0}% (官方推导值)";
        }
        else if (adapter?.IsDemo == true)
        {
            quotaText = "DEMO 合成（零真实消耗）";
        }

        var connLabel = disc?.ConnectionState switch
        {
            ConnectionState.Connected => "可连接",
            ConnectionState.InstalledNotLoggedIn => "已安装·未登录",
            ConnectionState.NotInstalled => "CLI未安装",
            _ => disc is null ? "探测中…" : disc.ConnectionState.ToString()
        };

        var block = _service.Settings.EmergencyStopActive ? " | 阻断：全局急停中"
            : disc?.ConnectionState == ConnectionState.InstalledNotLoggedIn ? $" | 阻断：{disc.BlockerReason}"
            : disc?.ConnectionState == ConnectionState.NotInstalled ? $" | 阻断：{disc.BlockerReason}"
            : "";

        TxtPreflightBar.Text = $"工作目录：{dirText}  ·  范围：{scopeText}  ·  额度：{quotaText}  ·  状态：{connLabel}{block}";
        // Always keep login/re-auth terminal button accessible for CLI harnesses that support interactive login
        // (e.g., when a stale token still passes session/new but fails with 401 on prompt!)
        BtnOpenLoginTerminal.Visibility = adapter is AcpGenericAdapter acp && !string.IsNullOrWhiteSpace(acp.LoginCommand)
            ? Visibility.Visible
            : Visibility.Collapsed;
        BtnOpenLoginTerminal.Content = disc?.ConnectionState == ConnectionState.InstalledNotLoggedIn
            ? "打开登录终端"
            : "重新登录终端";
    }

    private void LoadCockpitHistoryForProject()
    {
        _cockpitMessages.Clear();
        if (_selectedProjectId is null) return;
        var msgs = _service.Store.ListMessages(_selectedProjectId, null, 0, 80)
            .Where(m => m.Message.Channel is "cockpit" or "review" or "handoff")
            .TakeLast(40)
            .ToList();
        foreach (var (_, m) in msgs)
        {
            var isUser = m.SenderId == "董事长";
            _cockpitMessages.Add(CreateBubbleVm(isUser, m.SenderId, $"#{m.Channel}", m.Body, m.CreatedAtUtc.ToLocalTime()));
            if (!isUser)
            {
                _lastAiReplyText = m.Body;
                _lastAiSender = m.SenderId;
            }
        }
        CockpitChatScroll.ScrollToEnd();
    }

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
        if (_activeRunCts is not null) return;
        if (_service.Settings.EmergencyStopActive)
        {
            MessageBox.Show("全局急停已激活，请先解除急停后再派发。", "安全阻断", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (CmbCockpitAdapter.SelectedItem is not IHarnessAdapter adapter)
        {
            MessageBox.Show("请先选择目标 Harness。", "提示");
            return;
        }

        var prompt = TxtCockpitPrompt.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;

        var proj = _selectedProjectId is null ? null : _service.Store.GetProject(_selectedProjectId);
        var workspacePath = proj?.RootPath ?? Environment.CurrentDirectory;
        var model = CmbCockpitModel.Text?.Trim();
        var effort = (CmbCockpitEffort.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var readOnly = (CmbCockpitSandbox.SelectedItem as ComboBoxItem)?.Content?.ToString() != "工作区写入";
        var task = CmbCockpitTask.SelectedItem as TaskRecord;
        var taskId = task?.TaskId ?? $"adhoc-{Guid.NewGuid().ToString("N")[..6]}";
        var runId = $"run-{Guid.NewGuid().ToString("N")[..8]}";
        var agentId = $"agent-{adapter.HarnessId}";

        var disc = _lastDiscoveries.FirstOrDefault(d => d.AdapterId == adapter.AdapterId);
        if (disc?.ConnectionState == ConnectionState.InstalledNotLoggedIn)
        {
            MessageBox.Show(disc.BlockerReason ?? "请先完成该 Harness 的登录。", "需要登录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        TxtCockpitPrompt.Clear();
        _cockpitMessages.Add(CreateBubbleVm(true, "董事长", $"{adapter.HarnessId} / {model ?? "default"}", prompt, DateTimeOffset.Now));
        var aiBubble = CreateBubbleVm(false, adapter.DisplayName, $"{model ?? "default"} · {(readOnly ? "只读" : "可写")}", "正在连接并等待输出…", DateTimeOffset.Now);
        _cockpitMessages.Add(aiBubble);
        CockpitChatScroll.ScrollToEnd();

        if (proj is not null)
        {
            _service.PostMessage(proj.ProjectId, "cockpit", "董事长", $"[@{agentId} | {model}] {prompt}",
                recipientId: agentId, taskId: task?.TaskId, source: "cockpit-ui", isDemo: adapter.IsDemo);
        }

        _activeRunCts = new CancellationTokenSource();
        BtnCockpitSend.IsEnabled = false;
        BtnCockpitCancel.IsEnabled = true;
        TxtCockpitRunStatus.Text = $"执行中 · {adapter.DisplayName} ({model ?? "default"})…";

        var sb = new StringBuilder();
        try
        {
            _service.Settings.AdapterPathOverrides.TryGetValue(adapter.AdapterId, out var ov);
            var req = new AdapterTaskRequest(
                proj?.ProjectId ?? "global",
                taskId,
                runId,
                agentId,
                workspacePath,
                prompt,
                ov,
                ModelName: string.IsNullOrWhiteSpace(model) || model == "default" ? null : model,
                ReadOnlySandbox: readOnly,
                ReasoningEffort: effort);

            var res = await adapter.RunTaskAsync(req, async ev =>
            {
                if (proj is not null) _service.Store.AppendEvent(ev);
                if (ev.Kind == EventKind.MessageDelta)
                {
                    sb.Append(ev.Summary);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        aiBubble.Content = sb.ToString();
                        CockpitChatScroll.ScrollToEnd();
                    });
                }
                else if (ev.Kind == EventKind.Progress && ev.Summary.Length > 2 && sb.Length == 0)
                {
                    sb.Append(ev.Summary);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        aiBubble.Content = sb.ToString();
                        CockpitChatScroll.ScrollToEnd();
                    });
                }
            }, _activeRunCts.Token);

            var finalText = sb.Length > 0 ? sb.ToString() : res.Summary;
            aiBubble.Content = res.Succeeded ? finalText : $"[{res.Error ?? "未完成"}] {finalText}";
            _lastAiReplyText = finalText;
            _lastAiSender = agentId;
            // If server rejected with 401/auth error, downgrade card status honestly instead of pretending Connected!
            if (!res.Succeeded && (finalText.Contains("401", StringComparison.OrdinalIgnoreCase) || finalText.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)))
            {
                var exAgent = _service.Store.GetAgent(agentId);
                if (exAgent is not null)
                    _service.Store.UpsertAgent(exAgent with { ConnectionState = ConnectionState.InstalledNotLoggedIn, WorkState = WorkState.Uncertain, StatusDetail = "认证已失效（401），请点击“打开登录终端”重新登录。" });
            }
            TxtCockpitRunStatus.Text = res.Succeeded ? $"已完成 · {DateTime.Now:HH:mm:ss} · 可直接转交复核或采纳为任务" : $"未完成：{res.Summary}";

            if (proj is not null)
            {
                _service.PostMessage(proj.ProjectId, "cockpit", agentId, aiBubble.Content,
                    recipientId: "董事长", taskId: task?.TaskId, source: adapter.AdapterId, isDemo: adapter.IsDemo);
            }
        }
        catch (Exception ex)
        {
            aiBubble.Content = "运行异常：" + PathSecurity.RedactSecrets(ex.Message);
            TxtCockpitRunStatus.Text = "异常终止";
        }
        finally
        {
            _activeRunCts.Dispose();
            _activeRunCts = null;
            BtnCockpitSend.IsEnabled = true;
            BtnCockpitCancel.IsEnabled = false;
            RefreshAllViews();
        }
    }

    private void BtnCockpitCancel_Click(object sender, RoutedEventArgs e)
    {
        _activeRunCts?.Cancel();
        TxtCockpitRunStatus.Text = "正在中断子进程树…";
    }

    private void BtnCopyLastReply_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastAiReplyText))
        {
            Clipboard.SetText(_lastAiReplyText);
            TxtCockpitRunStatus.Text = "已复制最新 AI 回复到剪贴板";
        }
    }

    private void BtnHandoffLastReply_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText)) return;
        _service.PostMessage(_selectedProjectId, "handoff", _lastAiSender ?? "ai",
            $"[交接复核]\n{_lastAiReplyText}", source: "cockpit-feedback", isDemo: _service.Settings.DemoModeEnabled);
        TxtCockpitRunStatus.Text = "已转交至 #handoff 频道供其他 AI 阅读与复核";
        RefreshAllViews();
    }

    private void BtnTaskFromLastReply_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText)) return;
        var title = $"来自 {_lastAiSender ?? "AI"} 的改进建议（{DateTime.Now:HH:mm}）";
        _service.CreateTask(_selectedProjectId, title, _lastAiReplyText, "完成修改并通过测试与独立审查",
            budgetCap: 1, isDemo: _service.Settings.DemoModeEnabled);
        TxtCockpitRunStatus.Text = "已采纳为新任务并加入任务面板！";
    }

    private void BtnSaveReplyToKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(_lastAiReplyText)) return;
        _service.RecordKnowledge(_selectedProjectId, "decision", $"来自 {_lastAiSender ?? "AI"} 的对话结论",
            _lastAiReplyText, "synapse-cockpit", _lastAiSender ?? "ai");
        TxtCockpitRunStatus.Text = "已记录到项目 knowledge/DECISIONS.md";
    }

    private void BtnOpenLoginTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (CmbCockpitAdapter.SelectedItem is AcpGenericAdapter acp && !string.IsNullOrWhiteSpace(acp.LoginCommand))
            LaunchLoginTerminal(acp);
    }

    private void BtnLoginSpecific_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cmd)
        {
            var adapterId = cmd == "codebuddy" ? "workbuddy-acp" : "trae-acp";
            if (_registry.Get(adapterId) is AcpGenericAdapter acp)
                LaunchLoginTerminal(acp);
        }
    }

    private void LaunchLoginTerminal(AcpGenericAdapter acp)
    {
        _service.Settings.AdapterPathOverrides.TryGetValue(acp.AdapterId, out var ov);
        var fullPath = acp.DiscoverExecutable(ov);
        if (string.IsNullOrEmpty(fullPath))
        {
            MessageBox.Show($"未找到 {acp.DisplayName} 可执行文件，请先确认安装路径。", "无法打开登录终端");
            return;
        }
        var cmdDisplay = acp.HarnessId == "workbuddy" ? "codebuddy（进入后输入 /login 完成登录）" : "traecli";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Arguments = $"-NoExit -Command \"Write-Host '请在下方完成 {cmdDisplay} 登录，完成后关闭窗口并回到 Synapse 点击探测适配器。' -ForegroundColor Cyan; & '{fullPath.Replace("'", "''")}'\""
        };
        Process.Start(psi);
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

            TopStatusHint.Text = $"探测完成 {DateTime.Now:HH:mm:ss}（已连接 {_lastDiscoveries.Count(x => x.ConnectionState == ConnectionState.Connected && !x.IsDemo)} · 待登录 {_lastDiscoveries.Count(x => x.ConnectionState == ConnectionState.InstalledNotLoggedIn && !x.IsDemo)}）";
            RefreshAllViews();
            UpdatePreflightBar();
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

    private void RefreshLiveCountsAndComms()
    {
        if (_selectedProjectId is null) return;
        var s = _service.Settings;
        var pendingDecs = _service.Store.ListDecisions(status: DecisionStatus.Pending, includeDemo: s.DemoModeEnabled);
        KpiDecisions.Text = pendingDecs.Count.ToString();
        NavDecisions.Content = pendingDecs.Count > 0 ? $"验收与决策中心 ({pendingDecs.Count})" : "验收与决策中心";

        var msgs = _service.Store.ListMessages(_selectedProjectId, string.IsNullOrEmpty(_currentChannel) ? null : _currentChannel, 0, 200);
        MessagesList.ItemsSource = msgs.Select(x => new
        {
            TimeLocal = x.Message.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            Channel = "#" + x.Message.Channel,
            x.Message.SenderId,
            x.Message.HopCount,
            x.Message.Body
        }).ToList();
        StatusFooterRight.Text = $"实时同步 {DateTime.Now:HH:mm:ss}";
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
        else _selectedProjectId = null;

        var projTasks = _selectedProjectId is null ? [] : _service.Store.ListTasks(_selectedProjectId, includeDemo: s.DemoModeEnabled);
        var prevTask = (CmbCockpitTask.SelectedItem as TaskRecord)?.TaskId;
        CmbCockpitTask.ItemsSource = projTasks;
        CmbCockpitTask.DisplayMemberPath = "Title";
        CmbCockpitTask.SelectedItem = projTasks.FirstOrDefault(t => t.TaskId == prevTask);
        _isInitializing = false;

        var agents = _service.Store.ListAgents(includeDemo: s.DemoModeEnabled);
        var quotas = _service.Store.ListQuotas(includeDemo: s.DemoModeEnabled);
        var realQuotas = quotas.Where(q => !q.IsDemo && q.Kind == QuotaKind.Percentage && q.Remaining.HasValue).ToList();
        var pendingDecs = _service.Store.ListDecisions(status: DecisionStatus.Pending, includeDemo: s.DemoModeEnabled);
        var allTasks = _service.Store.ListTasks(includeDemo: s.DemoModeEnabled);

        KpiConnected.Text = agents.Count(a => !a.IsDemo && a.ConnectionState == ConnectionState.Connected).ToString();
        KpiConnectedSub.Text = $"已连接 / 待登录 {agents.Count(a => !a.IsDemo && a.ConnectionState == ConnectionState.InstalledNotLoggedIn)} / 总计 {agents.Count(a => !a.IsDemo)}";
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

        TasksList.ItemsSource = projTasks.Select(t => new TaskVm(t)).ToList();
        if (_selectedProjectId is not null)
        {
            var proj = _service.Store.GetProject(_selectedProjectId);
            if (proj is not null)
                SuggestionsList.ItemsSource = DispatchScheduler.ComputeSuggestions(projTasks, agents, quotas, s, proj);
            RefreshLiveCountsAndComms();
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
        UpdatePreflightBar();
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
            ConnectionState.InstalledNotLoggedIn => ("已安装·未登录", new SolidColorBrush(Color.FromRgb(64, 48, 18)), new SolidColorBrush(Color.FromRgb(253, 230, 138))),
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
            WorkLine = a.IsManagedSession ? $"工作状态：{workZh}（Synapse 托管）" : "工作状态：未知（未连接或外部客户端）",
            QuotaLine = quotaText,
            Detail = a.StatusDetail ?? ""
        };
    }

    private static CockpitBubbleVm CreateBubbleVm(bool isUser, string sender, string tag, string content, DateTimeOffset time) => new()
    {
        HeaderText = $"{sender} · {tag}",
        TimeText = time.ToString("HH:mm:ss"),
        Content = content,
        BubbleBg = isUser ? new SolidColorBrush(Color.FromRgb(25, 38, 62)) : new SolidColorBrush(Color.FromRgb(27, 33, 44)),
        BubbleBorder = isUser ? new SolidColorBrush(Color.FromRgb(59, 98, 168)) : new SolidColorBrush(Color.FromRgb(42, 51, 67)),
        HeaderFg = isUser ? new SolidColorBrush(Color.FromRgb(147, 197, 253)) : new SolidColorBrush(Color.FromRgb(167, 243, 208)),
        BubbleMargin = isUser ? new Thickness(90, 0, 0, 10) : new Thickness(0, 0, 60, 10)
    };

    private void ProjectSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _selectedProjectId = ProjectSelector.SelectedValue as string;
        RefreshAllViews();
        LoadCockpitHistoryForProject();
    }

    private void BtnTogglePause_Click(object sender, RoutedEventArgs e) => _service.SetDispatchPaused(!_service.Settings.DispatchPaused);
    private void BtnEmergencyStop_Click(object sender, RoutedEventArgs e)
    {
        if (_service.Settings.EmergencyStopActive) _service.ClearEmergencyStop();
        else _service.TriggerEmergencyStop("用户在顶部栏触发急停");
    }

    private void ChkDemoMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _service.SetDemoMode(ChkDemoMode.IsChecked == true);
        PopulateCockpitAdapters();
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
        catch (Exception ex) { MessageBox.Show(ex.Message, "注册项目失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void BtnCreateTask_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null) { MessageBox.Show("请先注册并选择一个项目。", "提示"); return; }
        if (string.IsNullOrWhiteSpace(TxtTaskTitle.Text)) { MessageBox.Show("请输入任务标题。", "提示"); return; }
        var scope = TxtTaskScope.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double? budget = double.TryParse(TxtTaskBudget.Text, out var b) ? b : null;
        _service.CreateTask(_selectedProjectId, TxtTaskTitle.Text,
            string.IsNullOrWhiteSpace(TxtTaskGoal.Text) ? TxtTaskTitle.Text : TxtTaskGoal.Text,
            "附产物 SHA-256 并通过独立审查", scopeFiles: scope, budgetCap: budget,
            isDemo: _service.Settings.DemoModeEnabled);
        TxtTaskTitle.Clear(); TxtTaskGoal.Clear(); TxtTaskScope.Clear();
    }

    private void BtnProvisionWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (TasksList.SelectedItem is not TaskVm vm) { MessageBox.Show("请先选中一个任务。", "提示"); return; }
        try
        {
            var res = _service.EnsureTaskWorkspace(vm.TaskId);
            MessageBox.Show($"已就绪：{res.Note}\n路径：{res.WorkspacePath}", "任务工作区");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "创建工作区失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void BtnSubmitTaskReview_Click(object sender, RoutedEventArgs e)
    {
        if (TasksList.SelectedItem is not TaskVm vm || !vm.Raw.IsDemo)
        {
            MessageBox.Show("此快捷按钮仅用于 [DEMO] 任务闭环演练；真实任务请在「对话 · 工作台」中直接派发。", "安全提示");
            return;
        }
        await RunDemoEndToEndAsync(vm.Raw);
    }

    private async void BtnRunDemoLoop_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.Settings.DemoModeEnabled) ChkDemoMode.IsChecked = true;
        var demoTask = _service.Store.ListTasks(includeDemo: true).FirstOrDefault(t => t.IsDemo && t.State is TaskState.Queued or TaskState.Ready);
        if (demoTask is null) { MessageBox.Show("当前没有待执行的 Demo 任务。", "提示"); return; }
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
        MessageBox.Show("[DEMO] 已完成闭环！请到「验收与决策中心」验收。", "Demo 演练完成");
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
        if (DecisionsList.SelectedItem is not DecisionVm vm) { MessageBox.Show("请先选择一条待处理决策。", "提示"); return; }
        if (!_service.ResolveDecisionAsHuman(vm.DecisionId, approve, TxtDecisionNote.Text))
            MessageBox.Show("该决策已处理或已过期。", "提示");
        TxtDecisionNote.Clear();
    }

    private void BtnAddKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectId is null || string.IsNullOrWhiteSpace(TxtKnowledgeTitle.Text)) return;
        _service.RecordKnowledge(_selectedProjectId, "decision", TxtKnowledgeTitle.Text, TxtKnowledgeContent.Text, "ui-manual", "董事长");
        TxtKnowledgeTitle.Clear(); TxtKnowledgeContent.Clear();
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
        if (!double.TryParse(TxtQuotaRem.Text, out var rem)) { MessageBox.Show("请输入有效的数字额度。", "提示"); return; }
        var acc = TxtQuotaAcc.Text.Trim();
        _service.Store.UpsertQuota(new QuotaSnapshot(
            $"q-manual-{acc}", acc, "manual", null, "manual-cap",
            QuotaKind.Calls, TxtQuotaUnit.Text.Trim(), rem, 0, rem, false,
            DateTimeOffset.UtcNow.AddDays(7), DateTimeOffset.UtcNow, QuotaSource.Manual, "manual", "用户手动记录", false));
        RefreshAllViews();
        MessageBox.Show("已保存手动额度记录。", "成功");
    }

    private sealed class CockpitBubbleVm : System.ComponentModel.INotifyPropertyChanged
    {
        private string _content = "";
        public string HeaderText { get; init; } = "";
        public string TimeText { get; init; } = "";
        public string Content { get => _content; set { _content = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Content))); } }
        public Brush BubbleBg { get; init; } = Brushes.Transparent;
        public Brush BubbleBorder { get; init; } = Brushes.Transparent;
        public Brush HeaderFg { get; init; } = Brushes.White;
        public Thickness BubbleMargin { get; init; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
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
