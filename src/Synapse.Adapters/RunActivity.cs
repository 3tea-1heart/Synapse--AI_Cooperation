using System.Text;
using Synapse.Core;

namespace Synapse.Adapters;

/// <summary>One foreground run. Called serially on the UI dispatcher.
/// A quiet transport is not evidence that a model is thinking or has crashed.</summary>
public sealed class RunActivity(string runId, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly long _start = (timeProvider ?? TimeProvider.System).GetTimestamp();
    private long? _last, _end;
    private readonly StringBuilder _body = new();
    private readonly Queue<string> _recent = new();
    private bool _newMessage, _stopping;
    private string _phase = "等待连接";
    private int _events;
    public string Reply => PathSecurity.RedactSecrets(_body.ToString());
    public string History => string.Join(Environment.NewLine, _recent);
    public bool Ended => _end.HasValue;

    private static string Duration(TimeSpan t) => $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";

    private void Record(string text, long now)
    {
        if (_recent.Count == 6) _recent.Dequeue();
        _recent.Enqueue($"{Duration(_clock.GetElapsedTime(_start, now))}  {text}");
    }

    public string Status
    {
        get
        {
            var now = _end ?? _clock.GetTimestamp();
            var elapsed = Duration(_clock.GetElapsedTime(_start, now));
            var quiet = _clock.GetElapsedTime(_last ?? _start, now);
            var phase = _stopping && !Ended ? "已请求停止，等待确认" : _phase;
            var gap = Ended ? "" : quiet.TotalSeconds >= 30
                ? $" · {Duration(quiet)} 无新事件，状态待确认"
                : _last.HasValue ? $" · {(int)quiet.TotalSeconds} 秒前有更新" : " · 尚无事件";
            return $"{phase} · {elapsed} · {_events} 个事件{gap}";
        }
    }

    public void StopRequested()
    {
        if (Ended || _stopping) return;
        _stopping = true;
        Record("已请求停止", _clock.GetTimestamp());
    }

    // Return true only when the displayed reply changed.
    public bool Observe(EventEnvelope e)
    {
        if (Ended || e.RunId != runId) return false;
        var now = _clock.GetTimestamp();
        _last = now;
        _events++;
        var phase = e.Kind switch
        {
            EventKind.Started => "已连接，等待输出",
            EventKind.ToolStarted or EventKind.ToolResult => e.Summary,
            EventKind.PermissionRequest => "需要人工审批",
            EventKind.UserInput => "需要输入",
            EventKind.MessageDelta => "正在回复",
            EventKind.MessageSnapshot => "收到整段回复",
            EventKind.Artifact => "收到产物",
            EventKind.Finished => "正在结束",
            EventKind.Failure => "收到异常",
            EventKind.Usage or EventKind.Heartbeat => _phase,
            _ => "有进度更新"
        };
        if (phase != _phase || e.Kind is EventKind.ToolStarted or EventKind.ToolResult)
            Record(phase, now);
        _phase = phase;
        if (e.Kind is not (EventKind.MessageDelta or EventKind.MessageSnapshot)) return false;
        if (string.IsNullOrEmpty(e.Summary)) return false;
        // Codex sends a full item after the deltas. Replace only the current
        // item so a completed reply is neither duplicated nor appended to progress.
        if (_newMessage)
        {
            _body.Append("\n\n");
            _itemStart = _body.Length;
        }
        _newMessage = e.Kind == EventKind.MessageSnapshot;
        if (_newMessage) _body.Length = _itemStart;
        _body.Append(e.Summary);
        return true;
    }
    private int _itemStart;

    public string Finish(AdapterRunResult result)
    {
        if (Ended) return _final!;
        _end = _clock.GetTimestamp();
        _phase = result.Succeeded ? "已完成" : result.Error switch
        {
            "cancelled" or "cancelled_killed" => "已停止",
            "approval_required" => "需要审批，本次已结束",
            _ => "未完成"
        };
        Record(_phase, _end.Value);
        var summary = PathSecurity.RedactSecrets(result.Summary);
        var body = Reply;
        if (result.Succeeded) return _final = string.IsNullOrWhiteSpace(body) ? summary : body;
        var partial = string.IsNullOrWhiteSpace(body) || body == summary ? "" : "\n\n**已收到的部分内容**\n\n" + body;
        return _final = $"**{_phase}**　{summary}{partial}";
    }

    // Older cockpit rows have only message text, without an outcome column.
    public static bool IsIncomplete(string body) =>
        body.StartsWith("**未完成**", StringComparison.Ordinal) ||
        body.StartsWith("**运行异常**", StringComparison.Ordinal) ||
        body.StartsWith("**已停止**", StringComparison.Ordinal) ||
        body.StartsWith("**需要审批，本次已结束**", StringComparison.Ordinal);

    private string? _final;
}
