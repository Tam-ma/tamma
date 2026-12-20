using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.FlowRunner;

/// <summary>What the client sends back for one directive.</summary>
public abstract record ClientReply
{
    /// <summary>A step receipt for an <c>execute</c> directive (<c>POST /workflows/next-step</c>).</summary>
    public sealed record Receipt(string StageId, StepReceipt Body) : ClientReply;

    /// <summary>An answer to an <c>await_human</c> directive (<c>POST /workflows/respond</c>).</summary>
    public sealed record Answer(string StageId, string WaitId, string? Choice, string? Text) : ClientReply;

    public JsonObject ToJson() => this switch
    {
        Receipt r => new JsonObject
        {
            ["kind"] = "receipt",
            ["stage_id"] = r.StageId,
            ["receipt"] = JsonNode.Parse(BrainCellWire.Serialize(r.Body)),
        },
        Answer a => new JsonObject
        {
            ["kind"] = "answer",
            ["stage_id"] = a.StageId,
            ["wait_id"] = a.WaitId,
            ["choice"] = a.Choice,
            ["answer"] = a.Text,
        },
        _ => throw new InvalidOperationException(),
    };

    /// <summary>Reads a reply; anything malformed is a <see cref="FormatException"/>.</summary>
    public static ClientReply FromJson(JsonObject o)
    {
        try
        {
            return Read(o);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException)
        {
            throw new FormatException($"a reply cannot be read: {e.Message}", e);
        }
    }

    private static ClientReply Read(JsonObject o)
    {
        var kind = o["kind"]?.GetValue<string>();
        var stage = o["stage_id"]?.GetValue<string>() ?? "";
        return kind switch
        {
            "receipt" => new Receipt(stage, JsonSerializer.Deserialize<StepReceipt>(
                (o["receipt"] as JsonObject ?? throw new FormatException("a receipt reply needs a receipt object")).ToJsonString(), BrainCellWire.Options)!),
            "answer" => new Answer(stage, o["wait_id"]?.GetValue<string>() ?? "", o["choice"]?.GetValue<string>(), o["answer"]?.GetValue<string>()),
            _ => throw new FormatException($"a reply needs kind receipt or answer, not '{kind}'"),
        };
    }
}

/// <summary>Stands in for the Desktop: answers each directive the bridge sends.</summary>
public interface IStepClient
{
    /// <summary>The reply to <paramref name="directive"/> (an <c>execute</c> or <c>await_human</c>), or null to stop.</summary>
    ClientReply? Reply(Directive directive);
}

/// <summary>A directive waiting for the client, from the root run or one of its children.</summary>
public sealed record Directive(string ElsaInstanceId, string BookmarkToken, string WorkflowId, InternalCellDecision Decision, bool IsChild,
    string? FlowId, string? FlowVersion)
{
    public string StageId => Decision switch
    {
        InternalCellDecision.Execute e => e.Step.StageId,
        InternalCellDecision.AwaitHuman h => h.Wait.StageId,
        _ => "",
    };
}

/// <summary>The start request the runner sends, from the command line or a recording.</summary>
public sealed record StartSpec(string Title, IReadOnlyList<string> Labels, string ProtocolVersion, IReadOnlyList<string> Capabilities, string? Trigger)
{
    public static StartSpec Default { get; } = new("Flow runner issue", Array.Empty<string>(), "v3", Array.Empty<string>(), null);

    public JsonObject ToJson() => new()
    {
        ["title"] = Title,
        ["labels"] = new JsonArray(Labels.Select(l => (JsonNode)l).ToArray()),
        ["protocol_version"] = ProtocolVersion,
        ["capabilities"] = new JsonArray(Capabilities.Select(c => (JsonNode)c).ToArray()),
        ["trigger"] = Trigger,
    };

    /// <summary>Reads a start request; anything malformed is a <see cref="FormatException"/>.</summary>
    public static StartSpec FromJson(JsonObject? o)
    {
        if (o is null) return Default;
        try
        {
            return new StartSpec(
                o["title"]?.GetValue<string>() ?? Default.Title,
                Strings(o["labels"]),
                o["protocol_version"]?.GetValue<string>() ?? Default.ProtocolVersion,
                Strings(o["capabilities"]),
                o["trigger"]?.GetValue<string>());
        }
        catch (InvalidOperationException e)
        {
            throw new FormatException($"start cannot be read: {e.Message}", e);
        }
    }

    private static List<string> Strings(JsonNode? node)
        => (node as JsonArray)?.Select(n => n?.GetValue<string>() ?? throw new FormatException("start has a null list entry")).ToList()
           ?? new List<string>();
}

/// <summary>
/// Drives one run through the bridge the way a Desktop client does: start, then answer each
/// directive — the root's or, after a fan-out, each child's — until the run finishes, the client
/// stops, the run is aborted, or <see cref="MaxInteractions"/> is reached. When every child of a
/// fan-out has ended, the driver reports their outcomes to the parent itself (the fan-in), as the
/// Desktop does; that is not a client reply.
/// </summary>
public sealed class Driver(FlowHost host, EventSink sink, IStepClient client)
{
    public const int MaxInteractions = 500;

    public sealed record Result(string Status, string? Detail, int Interactions);

    public async Task<Result> RunAsync(StartSpec start, CancellationToken ct)
    {
        var workflowId = RootWorkflowIdFor(host.Flow.FlowId);
        if (workflowId is null)
            return Finish(new Result("not_a_root", $"{host.Flow.FlowId} is only started by another flow; run that flow", 0));

        sink.Emit("run.started", new JsonObject
        {
            ["workflow_id"] = workflowId,
            ["requires_engine"] = host.Flow.RequiresEngine,
            ["sha256"] = host.Flow.Sha256,
            ["start"] = start.ToJson(),
            ["breakpoints"] = new JsonArray(host.Scope.Control.Breakpoints.Select(b => (JsonNode)b).ToArray()),
            ["store"] = "memory",
        });

        var runId = "runner-" + Guid.NewGuid().ToString("N")[..12];
        var started = await CallAsync(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = FlowHost.Caller(),
            WorkflowId = workflowId,
            Issue = new IssueContext { Title = start.Title, Labels = start.Labels.ToList() },
            ProtocolVersion = start.ProtocolVersion,
            Capabilities = start.Capabilities.Count == 0 ? null : start.Capabilities.ToList(),
            Trigger = start.Trigger,
            // Desktop-only roots need a thread's run context; the runner is one device and one thread.
            RunContext = new RunContext { DeviceId = "runner-device", ThreadId = "runner-thread", Origin = RunOrigin.Chat },
        }, ct)).ConfigureAwait(false);
        if (started is null) return Finish(new Result("aborted", null, 0));
        Directed(started, root: true);
        if (!started.Ok) return Finish(Failed(started, 0));

        var rootId = started.Value!.ElsaInstanceId;
        var last = started.Value;
        var interactions = 0;
        while (interactions < MaxInteractions)
        {
            host.Scope.Control.Poll(sink);
            if (host.Scope.Control.Aborted) return Finish(new Result("aborted", null, interactions));

            var (next, fanIn) = await NextAsync(last, rootId, ct).ConfigureAwait(false);
            if (fanIn is not null)
            {
                sink.Emit("bridge.fan_in", new JsonObject
                {
                    ["elsa_instance_id"] = rootId,
                    ["stage_id"] = fanIn.StageId,
                    ["children"] = JsonNode.Parse(BrainCellWire.Serialize(fanIn.Children)),
                });
                var joined = await CallAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(),
                    ElsaInstanceId = rootId,
                    BookmarkToken = fanIn.BookmarkToken,
                    StepSeq = (uint)(interactions + 1),
                    StageId = fanIn.StageId,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
                    Children = fanIn.Children,
                }, ct)).ConfigureAwait(false);
                interactions++;
                if (joined is null) return Finish(new Result("aborted", null, interactions));
                Directed(joined, root: true);
                if (!joined.Ok) return Finish(Failed(joined, interactions));
                last = joined.Value!;
                continue;
            }
            if (next is null)
            {
                return Finish(last.ElsaInstanceId == rootId && IsTerminal(last.Decision)
                    ? new Result("finished", TerminalOf(last.Decision), interactions)
                    : new Result("bridge_error", "the run has no pending step and did not end", interactions));
            }

            var reply = client.Reply(next);
            if (reply is null) return Finish(new Result("client_stopped", $"no reply for {next.StageId}", interactions));
            var replyJson = reply.ToJson();
            replyJson["elsa_instance_id"] = next.ElsaInstanceId;
            replyJson["child"] = next.IsChild;
            sink.Emit("client.reply", replyJson);

            var response = reply switch
            {
                ClientReply.Receipt r => await CallAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(),
                    ElsaInstanceId = next.ElsaInstanceId,
                    BookmarkToken = next.BookmarkToken,
                    StepSeq = (uint)(interactions + 1),
                    StageId = r.StageId,
                    Receipt = r.Body,
                }, ct)).ConfigureAwait(false),
                ClientReply.Answer a => await CallAsync(b => b.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(),
                    ElsaInstanceId = next.ElsaInstanceId,
                    BookmarkToken = next.BookmarkToken,
                    WaitId = a.WaitId,
                    Choice = a.Choice,
                    Answer = a.Text,
                }, ct)).ConfigureAwait(false),
                _ => throw new InvalidOperationException(),
            };
            interactions++;
            if (response is null) return Finish(new Result("aborted", null, interactions));
            Directed(response, root: !next.IsChild);
            if (!response.Ok) return Finish(Failed(response, interactions));
            last = response.Value!;
        }
        return Finish(new Result("max_interactions", $"stopped after {MaxInteractions} replies", interactions));
    }

    /// <summary>One bridge call; null when the person aborted during it (the flow stops where it is, so its answer means nothing).</summary>
    private async Task<BrainCellResult<T>?> CallAsync<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        try
        {
            var result = await host.BridgeAsync(call).ConfigureAwait(false);
            return host.Scope.Control.Aborted ? null : result;
        }
        catch (Exception) when (host.Scope.Control.Aborted)
        {
            return null;
        }
    }

    private sealed record FanIn(string StageId, string BookmarkToken, List<InternalChildResult> Children);

    /// <summary>What comes next: the directive just returned, else a waiting child's, else the fan-in once every child ended, else the root's.</summary>
    private async Task<(Directive? Directive, FanIn? FanIn)> NextAsync(InternalCellDirectiveResponse last, string rootId, CancellationToken ct)
    {
        if (last.Decision is InternalCellDecision.Execute or InternalCellDecision.AwaitHuman)
            return (new Directive(last.ElsaInstanceId, last.BookmarkToken, last.WorkflowId ?? host.Flow.FlowId, last.Decision,
                last.ElsaInstanceId != rootId, last.FlowId, last.FlowVersion), null);

        var active = await host.BridgeAsync(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = FlowHost.Caller() }, ct))
            .ConfigureAwait(false);
        if (!active.Ok) return (null, null);
        var root = active.Value!.Runs.FirstOrDefault(r => r.ElsaInstanceId == rootId);
        if (root is null) return (null, null);
        foreach (var child in root.Children ?? new List<ActiveRunDto>())
            if (child.Decision is InternalCellDecision.Execute or InternalCellDecision.AwaitHuman)
                return (new Directive(child.ElsaInstanceId, child.BookmarkToken, child.WorkflowId, child.Decision, IsChild: true, child.FlowId, child.FlowVersion), null);
        if (root.ChildInstanceIds is { Count: > 0 } ids && await host.ChildOutcomesAsync(ids, ct).ConfigureAwait(false) is { } outcomes)
            return (null, new FanIn(root.StageId, root.BookmarkToken, outcomes));
        return root.Decision is InternalCellDecision.Execute or InternalCellDecision.AwaitHuman
            ? (new Directive(root.ElsaInstanceId, root.BookmarkToken, root.WorkflowId, root.Decision, IsChild: false, root.FlowId, root.FlowVersion), null)
            : (null, null);
    }

    private static bool IsTerminal(InternalCellDecision decision) => decision is InternalCellDecision.Complete
        or InternalCellDecision.NotDelivered or InternalCellDecision.Escalate or InternalCellDecision.Halt;

    private void Directed(BrainCellResult<InternalCellDirectiveResponse> result, bool root)
    {
        var fields = new JsonObject { ["root"] = root };
        if (result.Ok)
        {
            var body = JsonNode.Parse(BrainCellWire.Serialize(result.Value!))!.AsObject();
            fields["elsa_instance_id"] = result.Value!.ElsaInstanceId;
            fields["decision"] = body["decision"]?.DeepClone();
            fields["run_flow_id"] = result.Value.FlowId;
            fields["run_flow_version"] = result.Value.FlowVersion;
        }
        else
        {
            fields["error"] = new JsonObject
            {
                ["status"] = result.StatusCode,
                ["code"] = result.Error,
                ["required_engine"] = result.RequiredEngine,
            };
        }
        sink.Emit("bridge.directive", fields);
    }

    private static Result Failed<T>(BrainCellResult<T> r, int interactions)
        => new(r.Error == "needs_newer_cell" ? "needs_newer_cell" : "bridge_error", $"{r.StatusCode} {r.Error}", interactions);

    private Result Finish(Result result)
    {
        sink.Emit("run.finished", new JsonObject
        {
            ["status"] = result.Status,
            ["detail"] = result.Detail,
            ["interactions"] = result.Interactions,
        });
        return result;
    }

    private static string? TerminalOf(InternalCellDecision decision) => decision switch
    {
        InternalCellDecision.Complete => "complete",
        InternalCellDecision.NotDelivered => "not_delivered",
        InternalCellDecision.Escalate e => $"escalate:{e.Directive.ReasonCode}",
        InternalCellDecision.Halt h => $"halt:{JsonSerializer.SerializeToNode(h.Reason.Code, BrainCellWire.Options)}",
        _ => decision.Kind,
    };

    /// <summary>The bridge <c>workflow_id</c> a client starts the flow with, or null when it is not a root.</summary>
    public static string? RootWorkflowIdFor(string flowId)
        => ElsaBrainCellBridgeService.RootWorkflows.FirstOrDefault(kv => kv.Value == flowId).Key;
}
