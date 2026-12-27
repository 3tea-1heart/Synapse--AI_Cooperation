using Synapse.Adapters;
using Synapse.Core;
using Xunit;

namespace Synapse.Tests;

public sealed class AcpSessionPoolTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeAcpCmd;
    private readonly string _fakeAcpJs;

    public AcpSessionPoolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"synapse-pool-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        // Minimal scripted ACP v1 stdio server in Node.js (zero network, zero real quota!)
        _fakeAcpJs = Path.Combine(_tempRoot, "fake-acp.js");
        File.WriteAllText(_fakeAcpJs, """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin });
            let initCount = 0;
            let turnCount = 0;
            const sid = 'sess-' + process.pid + '-' + Math.random().toString(16).slice(2, 6);
            rl.on('line', line => {
              if (!line.trim()) return;
              const j = JSON.parse(line);
              if (j.method === 'initialize') {
                initCount++;
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: j.id, result: { protocolVersion: 1, agentInfo: { name: 'fake-acp', version: '1.0' } } }) + '\n');
              } else if (j.method === 'session/new') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: j.id, result: { sessionId: sid } }) + '\n');
              } else if (j.method === 'session/prompt') {
                turnCount++;
                const txt = (j.params?.prompt?.[0]?.text || '');
                if (txt.includes('TRIGGER_401')) {
                  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: j.id, error: { code: -32000, message: 'Auth error', data: { message: '401 Authentication required' } } }) + '\n');
                  return;
                }
                for (const [sessionUpdate,status] of [['tool_call','in_progress'],['tool_call_update','completed']]) {
                  const update={sessionUpdate,kind:'read',toolCallId:'test',title:'PRIVATE_TOOL_ARGS',status};
                  process.stdout.write(JSON.stringify({ jsonrpc:'2.0',method:'session/update',params:{sessionId:sid,update} })+'\n');
                }
                // Emit a private thought chunk that MUST be filtered out!
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'agent_thought_chunk', content: { text: 'SECRET_THOUGHT' } } } }) + '\n');
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { update: { sessionUpdate: 'agent_message_chunk', content: { text: `pid=${process.pid};init=${initCount};turn=${turnCount}` } } } }) + '\n');
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: j.id, result: { stopReason: 'end_turn' } }) + '\n');
              }
            });
            """);

        _fakeAcpCmd = Path.Combine(_tempRoot, "fake-acp.cmd");
        File.WriteAllText(_fakeAcpCmd, $"@echo off\r\nnode \"{_fakeAcpJs}\"\r\n");
    }

    private AcpGenericAdapter MakeFakeAdapter(AcpSessionPool pool) =>
        new AcpGenericAdapter("fake-acp", "Fake ACP", "fake", [_fakeAcpCmd], [], [], "fake")
            .WithPool(pool);

    [Fact]
    public async Task WarmReuse_SameWorkspaceAndModel_ReusesExactPidAndFiltersThought()
    {
        using var pool = new AcpSessionPool();
        var adapter = MakeFakeAdapter(pool);
        var ws = Path.Combine(_tempRoot, "ws1");
        Directory.CreateDirectory(ws);

        var out1 = new List<string>();
        var events = new List<EventEnvelope>();
        var r1 = await adapter.RunTaskAsync(new AdapterTaskRequest("p1", "t1", "r1", "ag", ws, "hello 1", _fakeAcpCmd, ModelName: "m1"),
            ev => { events.Add(ev); if (ev.Kind == EventKind.MessageDelta) out1.Add(ev.Summary); return Task.CompletedTask; });
        Assert.Contains(events, ev => ev.Kind == EventKind.ToolStarted);
        Assert.Contains(events, ev => ev.Kind == EventKind.ToolResult);
        Assert.DoesNotContain(events, ev => ev.PayloadJson.Contains("PRIVATE_TOOL_ARGS") || ev.Summary.Contains("PRIVATE_TOOL_ARGS"));
        Assert.True(r1.Succeeded);
        var reply1 = string.Join("", out1);
        Assert.Contains("init=1;turn=1", reply1);
        Assert.DoesNotContain("SECRET_THOUGHT", reply1);

        var out2 = new List<string>();
        var r2 = await adapter.RunTaskAsync(new AdapterTaskRequest("p1", "t2", "r2", "ag", ws, "hello 2", _fakeAcpCmd, ModelName: "m1"),
            ev => { if (ev.Kind == EventKind.MessageDelta) out2.Add(ev.Summary); return Task.CompletedTask; });
        Assert.True(r2.Succeeded);
        var reply2 = string.Join("", out2);
        Assert.Contains("init=1;turn=2", reply2);
        Assert.Equal(r1.SessionId, r2.SessionId);
        Assert.Equal(1, pool.ActiveCount);
        Assert.Equal(2, pool.GetStats()[0].TurnCount);
    }

    [Fact]
    public async Task DifferentWorkspaces_GetIsolatedSessions()
    {
        using var pool = new AcpSessionPool();
        var adapter = MakeFakeAdapter(pool);
        var wsA = Path.Combine(_tempRoot, "wsA");
        var wsB = Path.Combine(_tempRoot, "wsB");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var rA = await adapter.RunTaskAsync(new AdapterTaskRequest("pA", "t1", "r1", "ag", wsA, "hi A", _fakeAcpCmd), _ => Task.CompletedTask);
        var rB = await adapter.RunTaskAsync(new AdapterTaskRequest("pB", "t2", "r2", "ag", wsB, "hi B", _fakeAcpCmd), _ => Task.CompletedTask);

        Assert.True(rA.Succeeded);
        Assert.True(rB.Succeeded);
        Assert.NotEqual(rA.SessionId, rB.SessionId);
        Assert.Equal(2, pool.ActiveCount);
    }

    [Fact]
    public async Task Auth401Error_EvictsSessionImmediately()
    {
        using var pool = new AcpSessionPool();
        var adapter = MakeFakeAdapter(pool);
        var ws = Path.Combine(_tempRoot, "ws401");
        Directory.CreateDirectory(ws);

        var r1 = await adapter.RunTaskAsync(new AdapterTaskRequest("p1", "t1", "r1", "ag", ws, "TRIGGER_401", _fakeAcpCmd), _ => Task.CompletedTask);
        Assert.False(r1.Succeeded);
        Assert.Contains("401", r1.Summary);
        Assert.Equal(0, pool.ActiveCount);

        // Next call after re-login spawns a fresh clean session!
        var r2 = await adapter.RunTaskAsync(new AdapterTaskRequest("p1", "t2", "r2", "ag", ws, "hello ok", _fakeAcpCmd), _ => Task.CompletedTask);
        Assert.True(r2.Succeeded);
        Assert.NotEqual(r1.SessionId, r2.SessionId);
        Assert.Equal(1, pool.ActiveCount);
    }

    [Fact]
    public async Task Dispose_TerminatesAllPooledProcesses()
    {
        var pool = new AcpSessionPool();
        var adapter = MakeFakeAdapter(pool);
        var ws = Path.Combine(_tempRoot, "wsDispose");
        Directory.CreateDirectory(ws);

        await adapter.RunTaskAsync(new AdapterTaskRequest("p1", "t1", "r1", "ag", ws, "hi", _fakeAcpCmd), _ => Task.CompletedTask);
        Assert.Equal(1, pool.ActiveCount);
        pool.Dispose();
        Assert.Equal(0, pool.ActiveCount);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
