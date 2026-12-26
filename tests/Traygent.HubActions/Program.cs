using System.IO.Pipes;
using System.Text.Json;
using Traygent.UI.Ipc;
using Traygent.UI.Protocol;
using Traygent.UI.State;

var scope="unit"+Guid.NewGuid().ToString("N");
var dir=Directory.CreateTempSubdirectory("traygent-test-");
Environment.SetEnvironmentVariable("TRAYGENT_DATA_DIR",dir.FullName);
using var server=new NamedPipeServerStream($"Traygent.v1.{scope}.ui",PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
using var timeout=new CancellationTokenSource(10000);
var ct=timeout.Token;
async Task<Envelope> Read(string expected)
{
    byte[] len=new byte[4]; await server.ReadExactlyAsync(len,ct);
    byte[] msg=new byte[BitConverter.ToInt32(len)]; await server.ReadExactlyAsync(msg,ct);
    var e=JsonSerializer.Deserialize<Envelope>(msg)!;
    if(e.Type!=expected) throw new Exception($"Unexpected {e.Type} instead of {expected}");
    return e;
}
async Task Reply(Envelope e,string type,object payload)
{
    var b=JsonSerializer.SerializeToUtf8Bytes(new {v=1,type,message_id=e.MessageId,payload});
    await server.WriteAsync(BitConverter.GetBytes(b.Length),ct);
    await server.WriteAsync(b,ct);
}
var store=new DockStore();
await using var client=new HubPipeClient(scope);
_ = new HubActions(store,client);
client.Start();
await server.WaitForConnectionAsync(ct);
await Read("ui.hello");
store.ApplySnapshot(new UiSnapshotDto{HubEpoch="fake", Sessions=[new(){Agent="test", SessionId="s",UnreadCompleted=1}]});
store.ClearAttentionForAgent("test");
var mark=await Read("ui.mark_read");
if(mark.Payload.GetProperty("agent").GetString()!="test") throw new Exception("Read scope");
await Reply(mark,"pong",new {});
Console.WriteLine("PASS per-agent mark read with no flyout");
ApprovalEventDto Event(string id,string category="command")=>new(){HubEpoch="fake",Approval=new(){RequestId=id,SessionId="s",Agent="test",AllowedActions=["approve_once"],Category=category,Revision=1,PolicyRevision=1}};
store.ApplyApprovalCreated(Event("pending"));
store.SetSessionAutoApprove("test","s",true);
store.ApplyApprovalCreated(Event("question","question"));
var a=Event("normal");
store.ApplyApprovalCreated(a);
store.ApplyApprovalCreated(a);
var decide=await Read("approval.decide");
if(decide.Payload.GetProperty("request_id").GetString()!="normal") throw new Exception("Unexpected decision");
await Reply(decide,"approval.resolved",new {request_id="normal",hub_epoch="fake"});
await Task.Delay(120);
if(store.TryGetApproval("normal")!=null || store.TryGetApproval("question")==null || store.TryGetApproval("pending")==null) throw new Exception("Wrong state");
var review=Event("review");
review.Approval.Risk.RequiresReview=true;
store.ApplyApprovalCreated(review);
var request=await Read("approval.review_begin");
if(request.Payload.GetProperty("request_id").GetString()!="review") throw new Exception("Unexpected review");
await Reply(request,"error",new {code="request_expired"});
await Task.Delay(120);
if(store.TryGetApproval("review")!=null) throw new Exception("Stale request retained");
Console.WriteLine("PASS manual default, opt-in auto decision, questions excluded, duplicate suppressed, expired review");

// --- Task Control & Dismiss-Only Isolated Tests ---
// 1. Codex JSON-RPC turn/interrupt: accepted, refused, and disconnected.
{
    var writer = new StringWriter();
    var okResp = "{\"id\":1,\"result\":{\"userAgent\":\"codex\"}}\n{\"id\":2,\"result\":{}}\n";
    var ok = await TaskControl.SendInterruptAsync(writer, new StringReader(okResp), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ct);
    if (!ok) throw new Exception("Expected accepted Codex turn/interrupt");
    var errResp = "{\"id\":1,\"result\":{\"userAgent\":\"codex\"}}\n{\"id\":2,\"error\":{\"code\":-32000,\"message\":\"no active turn\"}}\n";
    var refused = await TaskControl.SendInterruptAsync(new StringWriter(), new StringReader(errResp), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ct);
    if (refused) throw new Exception("Expected refused Codex turn/interrupt to return false");
    var disc = await TaskControl.SendInterruptAsync(new StringWriter(), new StringReader(""), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ct);
    if (disc) throw new Exception("Expected disconnected Codex proxy to return false");
}

// 2. TaskControl guardrails: pending approval blocked, idle blocked, invalid turnId blocked, Antigravity plugin signal + ack works.
{
    var sid = Guid.NewGuid().ToString("D");
    var turn = Guid.NewGuid().ToString("D");
    if (await TaskControl.RequestAsync(new SessionViewDto { Agent = "antigravity", SessionId = sid, TurnId = turn, State = "waiting", PendingCount = 1 }))
        throw new Exception("Pending approval must block stop request");
    if (await TaskControl.RequestAsync(new SessionViewDto { Agent = "antigravity", SessionId = sid, TurnId = turn, State = "idle", PendingCount = 0 }))
        throw new Exception("Idle session must block stop request");
    if (await TaskControl.RequestAsync(new SessionViewDto { Agent = "antigravity", SessionId = sid, TurnId = "not-a-guid", State = "running", PendingCount = 0 }))
        throw new Exception("Invalid turnId must block stop request");

    var agDir = Path.Combine(dir.FullName, "task-control", "antigravity");
    Directory.CreateDirectory(agDir);
    await File.WriteAllTextAsync(Path.Combine(agDir, $"{sid}.active"), turn, ct);
    var ackTask = Task.Run(async () =>
    {
        var reqPath = Path.Combine(agDir, $"{turn}.request");
        for (var i = 0; i < 40 && !File.Exists(reqPath); i++) await Task.Delay(25, ct);
        if (File.Exists(reqPath))
            await File.WriteAllTextAsync(Path.Combine(agDir, $"{turn}.ack"), "requested", ct);
    }, ct);
    var signaled = await TaskControl.RequestAsync(new SessionViewDto { Agent = "antigravity", SessionId = sid, TurnId = turn, State = "running", PendingCount = 0 });
    await ackTask;
    if (!signaled) throw new Exception("Expected Antigravity plugin signal to succeed with requested ack");
}

// 3. Clean-only card dismissal hides matching stale snapshot, leaves parent/approvals intact, and recovers on new activity.
{
    var parent = new SessionViewDto { Agent = "deepseek_harness", SessionId = "parent-1", TurnId = Guid.NewGuid().ToString("D"), State = "running", UpdatedTickMs = 100 };
    var child = new SessionViewDto { Agent = "deepseek_harness", SessionId = "child-1", TurnId = Guid.NewGuid().ToString("D"), State = "running", UpdatedTickMs = 100 };
    store.ApplySnapshot(new UiSnapshotDto { HubEpoch = "fake", Sessions = [parent, child] });
    if (!store.DismissTask(child, "fake")) throw new Exception("DismissTask should succeed for current child");
    if (store.Sessions.Any(x => x.SessionId == "child-1")) throw new Exception("Dismissed child should be hidden");
    if (!store.Sessions.Any(x => x.SessionId == "parent-1")) throw new Exception("Parent session must remain visible");
    // Re-applying identical stale snapshot keeps child hidden.
    store.ApplySnapshot(new UiSnapshotDto { HubEpoch = "fake", Sessions = [parent, child] });
    if (store.Sessions.Any(x => x.SessionId == "child-1")) throw new Exception("Stale snapshot should stay suppressed");
    // New activity (newer UpdatedTickMs) automatically restores the card.
    var childNext = new SessionViewDto { Agent = "deepseek_harness", SessionId = "child-1", TurnId = Guid.NewGuid().ToString("D"), State = "running", UpdatedTickMs = 200 };
    store.ApplySessionUpdated(new SessionUpdatedDto { HubEpoch = "fake", Session = childNext });
    if (!store.Sessions.Any(x => x.SessionId == "child-1")) throw new Exception("New activity must restore dismissed card");
}
// 4. In-flight auto-approved approval must NOT turn capsule icon orange or bump TotalPendingCount.
{
    var beforePending = store.TotalPendingCount;
    store.SetSessionAutoApprove("auto_agent", "auto-s", true);
    store.ApplyApprovalCreated(new ApprovalEventDto
    {
        HubEpoch = "fake",
        Approval = new ApprovalViewDto
        {
            RequestId = "auto-req-1",
            SessionId = "auto-s",
            Agent = "auto_agent",
            AllowedActions = ["approve_once"],
            Category = "command",
            Revision = 1,
            PolicyRevision = 1
        }
    });
    if (store.TotalPendingCount != beforePending)
        throw new Exception("In-flight auto-approved request must not increment TotalPendingCount");
    if (store.Approvals.Any(a => a.RequestId == "auto-req-1"))
        throw new Exception("In-flight auto-approved request must not appear in flyout Approvals");
    if (store.GetCapsuleSummaries().Any(x => x.AgentKey == "auto_agent" && x.State == AgentVisualState.Pending))
        throw new Exception("In-flight auto-approved request must not flash capsule orange");
}
Console.WriteLine("PASS task-control Codex JSON-RPC, Antigravity ticket ack, pending guard, and dismiss-only recovery");

