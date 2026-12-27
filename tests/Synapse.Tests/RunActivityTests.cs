using System.Text.Json;
using Synapse.Adapters;
using Synapse.Core;
using Xunit;

namespace Synapse.Tests;

public sealed class RunActivityTests
{
    private sealed class ManualClock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static EventEnvelope E(EventKind kind, string summary) =>
        new("e","adapter","test",null,"p","agent","s","r","t",DateTimeOffset.UtcNow,0,kind,"{}",summary,null);

    [Fact]
    public void QuietIsNotFailure_AndStopNeedsConfirmation()
    {
        var clock = new ManualClock();
        var run = new RunActivity("r",clock);
        Assert.Contains("等待连接",run.Status);
        run.Observe(E(EventKind.Started,"ignored"));
        clock.Seconds = 31;
        Assert.Contains("无新事件",run.Status);
        Assert.False(run.Ended);
        run.Observe(E(EventKind.ToolStarted,"执行命令开始"));
        Assert.DoesNotContain("无新事件",run.Status);
        run.StopRequested();
        run.Observe(E(EventKind.MessageDelta,"late"));
        Assert.Contains("等待确认",run.Status);
        run.Finish(new(false,null,null,"中断","cancelled"));
        clock.Seconds = 765;
        Assert.Contains("已停止",run.Status);
        Assert.Contains("00:31",run.Status);
        Assert.False(run.Observe(E(EventKind.MessageDelta,"zombie")));
        Assert.Equal("late",run.Reply);
    }

    [Fact]
    public void NonReplyEventsAndFullSnapshotsDoNotPolluteText()
    {
        var run = new RunActivity("r");
        run.Observe(E(EventKind.Progress,"noise"));
        run.Observe(E(EventKind.ToolStarted,"读取文件开始"));
        run.Observe(E(EventKind.MessageDelta,"first"));
        run.Observe(E(EventKind.MessageSnapshot,"first complete"));
        run.Observe(E(EventKind.ToolResult,"读取文件结束"));
        run.Observe(E(EventKind.MessageDelta,"foreign") with { RunId = "other" });
        run.Observe(E(EventKind.MessageDelta,"second"));
        run.Observe(E(EventKind.MessageSnapshot,"second"));
        Assert.Equal("first complete\n\nsecond",run.Finish(new(true,0,null,"ok",null)));
        Assert.DoesNotContain("noise",run.History);
        Assert.Contains("读取文件结束",run.History);
    }

    [Fact]
    public void PartialOutputNeverHidesApprovalOrFailure()
    {
        var run = new RunActivity("r");
        run.Observe(E(EventKind.MessageDelta,"partial"));
        var result = run.Finish(new(false,null,null,"please confirm","approval_required"));
        Assert.Contains("审批",run.Status);
        Assert.True(RunActivity.IsIncomplete(result));
        Assert.True(RunActivity.IsIncomplete("**未完成**：stream_closed"));
        Assert.False(RunActivity.IsIncomplete("文档中提及 **未完成** 不会被丢弃"));
        Assert.Contains("please confirm",result);
        Assert.Contains("partial",result);
        Assert.Equal(result,run.Finish(new(true,0,null,"ignore",null)));
    }

    [Fact]
    public void HistoryIsBoundedAndDoesNotIncludeReplyData()
    {
        var run = new RunActivity("r");
        for (var i=0;i<100;i++) run.Observe(E(EventKind.ToolStarted,"工具调用开始"));
        run.Observe(E(EventKind.MessageDelta,"private response"));
        Assert.Equal(6,run.History.Split(Environment.NewLine).Length);
        Assert.DoesNotContain("private response",run.History);
        Assert.Contains("101 个事件",run.Status);
    }

    [Theory]
    [InlineData("end_turn",true)]
    [InlineData("cancelled",false)]
    [InlineData("max_tokens",false)]
    [InlineData("refusal",false)]
    [InlineData("unknown",false)]
    public void AcpEndRequiresExplicitSuccess(string stopReason,bool ok)
    {
        var root = JsonSerializer.SerializeToElement(new { result = new { stopReason } });
        Assert.Equal(ok,ProtocolActivity.AcpEnd(root,"s").Succeeded);
    }

    [Theory]
    [InlineData("completed",true)]
    [InlineData("failed",false)]
    [InlineData("interrupted",false)]
    [InlineData("inProgress",false)]
    public void CodexEndMatchesTurnAndStatus(string status,bool ok)
    {
        var root = JsonSerializer.SerializeToElement(new { @params = new {
            threadId="s", turn = new { id="t", status, error=new { message="quota exhausted" } }
        }});
        var res = ProtocolActivity.CodexEnd(root,"s","t");
        Assert.Equal(ok,res.Succeeded);
        if (status=="failed") Assert.Equal("quota exhausted",res.Summary);
        Assert.False(ProtocolActivity.CodexEnd(root,"s","other").Succeeded);
        Assert.False(ProtocolActivity.CodexEnd(root,"other","t").Succeeded);
    }

    [Fact]
    public void PublicToolMetadataOnly()
    {
        var tool = JsonSerializer.SerializeToElement(new { method="item/completed", @params=new {
            item=new {type="commandExecution", command="secret", aggregatedOutput="do not echo",exitCode=1}
        }});
        var parsed=ProtocolActivity.Tool(tool);
        Assert.Equal(EventKind.ToolResult,parsed?.Kind);
        Assert.Equal("执行命令未成功",parsed?.Summary);
        var privateItem=JsonSerializer.SerializeToElement(new {method="item/started",@params=new {item=new {type="reasoning"}}});
        Assert.Null(ProtocolActivity.Tool(privateItem));
        var acp=JsonSerializer.SerializeToElement(new {method="session/update",@params=new {
            update=new {sessionUpdate="tool_call_update",kind="edit",title="secret",status="failed"}
        }});
        Assert.Equal("编辑文件失败",ProtocolActivity.Tool(acp)?.Summary);
    }
}
