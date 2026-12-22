using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.FlowRunner;

/// <summary>What the client sends back for one directive.</summary>
public abstract record ClientReply
{
    /// <summary>A step receipt for an <c>execute</c> directive (<c>POST /workflows/next-step</c>).</summary>
    public sealed record Receipt(string StageId, StepReceipt Body) : ClientReply;

    /// <summary>
    /// An answer to an <c>await_human</c> directive (<c>POST /workflows/respond</c>), or, when
    /// <paramref name="Expired"/>, none: the wait's deadline passes.
    /// </summary>
    public sealed record Answer(string StageId, string WaitId, string? Choice, string? Text, bool Expired = false) : ClientReply;

    public JsonObject ToJson()
    {
        var json = Json();
        if (this is Answer { Expired: true }) json["expired"] = true;
        return json;
    }

    private JsonObject Json() => this switch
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
        var expired = ExpiredOf(o, $"the reply for '{stage}'");
        if (expired && kind != "answer") throw new FormatException($"the reply for '{stage}': expired goes with an answer");
        return kind switch
        {
            "receipt" => new Receipt(stage, JsonSerializer.Deserialize<StepReceipt>(
                (o["receipt"] as JsonObject ?? throw new FormatException("a receipt reply needs a receipt object")).ToJsonString(), BrainCellWire.Options)!),
            "answer" => new Answer(stage, o["wait_id"]?.GetValue<string>() ?? "", o["choice"]?.GetValue<string>(), o["answer"]?.GetValue<string>(), expired),
            _ => throw new FormatException($"a reply needs kind receipt or answer, not '{kind}'"),
        };
    }

    /// <summary>The <c>expired</c> field of a reply or a stub; a wait that expires has no choice or answer.</summary>
    internal static bool ExpiredOf(JsonObject o, string where)
    {
        if (!o.TryGetPropertyValue("expired", out var expired)) return false;
        if (expired is null) throw new FormatException($"{where}: expired is true or false");
        if (!expired.GetValue<bool>()) return false;
        return o["choice"] is null && o["answer"] is null ? true
            : throw new FormatException($"{where}: an expired wait has no choice or answer");
    }
}

/// <summary>Stands in for the Desktop: answers each directive the bridge sends.</summary>
public interface IStepClient
{
    /// <summary>The reply to <paramref name="directive"/> (an <c>execute</c> or <c>await_human</c>), or null to stop.</summary>
    ClientReply? Reply(Directive directive);

    /// <summary>How many targets the child flow of a stage listed. Asked once, when the cell wants that number with the report on the child.</summary>
    int? TargetsListedBy(string workflowId, string instanceId, string stageId) => 1;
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
public sealed record StartSpec(string Title, IReadOnlyList<string> Labels, string ProtocolVersion, IReadOnlyList<string> Capabilities, string? Trigger,
    IReadOnlyDictionary<string, string>? Inputs = null)
{
    public static StartSpec Default { get; } = new("Flow runner issue", Array.Empty<string>(), "v3", Array.Empty<string>(), null);

    public JsonObject ToJson()
    {
        var json = Fields();
        if (Inputs is not null) json["inputs"] = new JsonObject(Inputs.Select(i => KeyValuePair.Create(i.Key, (JsonNode?)i.Value)));
        return json;
    }

    private JsonObject Fields() => new()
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
                o["trigger"]?.GetValue<string>(),
                o["inputs"]?.AsObject().ToDictionary(i => i.Key, i => i.Value?.GetValue<string>() ?? throw new FormatException("start has an input without a value")));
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
/// <param name="views">Also emit what the bridge shows a client: its active runs after each directive, the run's events at the end.</param>
public sealed class Driver(FlowHost host, EventSink sink, IStepClient client, bool views = false)
{
    public const int MaxInteractions = 500;

    public sealed record Result(string Status, string? Detail, int Interactions);

    public async Task<Result> RunAsync(StartSpec start, CancellationToken ct)
    {
        var workflowId = RootWorkflowIdFor(host.Flow.FlowId);
        if (workflowId is null)
            return Finish(new Result("not_a_root", $"{host.Flow.FlowId} is only started by another flow; run that flow", 0));

        var runId = "runner-" + Guid.NewGuid().ToString("N")[..12];
        var result = await DriveAsync(workflowId, runId, start, ct).ConfigureAwait(false);
        if (views && _rootId is not null)
            View("bridge.events", await host.BridgeAsync(b => b.EventsAsync(
                new InternalCellEventsRequest { RunId = runId, Caller = FlowHost.Caller(host.Options.Pool), ElsaInstanceId = _rootId }, ct)).ConfigureAwait(false));
        return Finish(result);
    }

    /// <summary>The run's instance, once it started.</summary>
    private string? _rootId;

    /// <summary>An input the start leaves out gets what a client would give for the start's labels, or the first value without <c>from_labels</c>.</summary>
    private static StartSpec WithInputs(StartSpec start, BrainFlowFile flow)
    {
        if (CatalogFlowPolicy.EffectiveSpecOf(flow)?.Inputs is not { } declared) return start;
        var inputs = declared.ToDictionary(i => i.Key, i => i.Value.ValueFor(start.Labels), StringComparer.Ordinal);
        foreach (var (name, value) in start.Inputs ?? new Dictionary<string, string>()) inputs[name] = value;
        return start with { Inputs = inputs };
    }

    private async Task<Result> DriveAsync(string workflowId, string runId, StartSpec start, CancellationToken ct)
    {
        start = WithInputs(start, host.Flow);
        sink.Emit("run.started", new JsonObject
        {
            ["workflow_id"] = workflowId,
            ["requires_engine"] = host.Flow.RequiresEngine,
            ["sha256"] = host.Flow.Sha256,
            ["start"] = start.ToJson(),
            ["protocol_version"] = ElsaBrainCellBridgeService.ProtocolOf(host.Options, start.ProtocolVersion, start.Capabilities).Version,
            ["breakpoints"] = new JsonArray(host.Scope.Control.Breakpoints.Select(b => (JsonNode)b).ToArray()),
            ["store"] = "memory",
        });

        var request = new InternalCellStartRequest
        {
            RunId = runId,
            Caller = FlowHost.Caller(host.Options.Pool),
            WorkflowId = workflowId,
            Issue = new IssueContext { Title = start.Title, Labels = start.Labels.ToList() },
            ProtocolVersion = start.ProtocolVersion,
            Capabilities = start.Capabilities.Count == 0 ? null : start.Capabilities.ToList(),
            Trigger = start.Trigger,
            Inputs = start.Inputs is { Count: > 0 } inputs ? new Dictionary<string, string>(inputs) : null,
            // Desktop-only roots need a thread's run context; the runner is one device and one thread.
            RunContext = new RunContext { DeviceId = "runner-device", ThreadId = "runner-thread", Origin = RunOrigin.Chat },
        };
        var started = await CallAsync(b => b.StartAsync(request, ct)).ConfigureAwait(false);
        if (started is null) return new Result("aborted", null, 0);
        _rootId = started.Value?.ElsaInstanceId;
        await DirectedAsync(started, root: true, ct).ConfigureAwait(false);
        if (!started.Ok) return Failed(started, 0);

        // Null after a child's wait expired: the bridge then shows what comes next.
        InternalCellDirectiveResponse? last = started.Value!;
        var interactions = 0;
        while (interactions < MaxInteractions)
        {
            host.Scope.Control.Poll(sink);
            if (host.Scope.Control.Aborted) return new Result("aborted", null, interactions);

            var (next, fanIn) = await NextAsync(last, _rootId!, ct).ConfigureAwait(false);
            if (fanIn is not null)
            {
                var asksTargets = _countTargets.Contains(fanIn.BookmarkToken);
                var targets = asksTargets ? client.TargetsListedBy(fanIn.WorkflowId, fanIn.ElsaInstanceId, fanIn.StageId) : null;
                var line = new JsonObject
                {
                    ["elsa_instance_id"] = fanIn.ElsaInstanceId,
                    ["stage_id"] = fanIn.StageId,
                    ["children"] = JsonNode.Parse(BrainCellWire.Serialize(fanIn.Children)),
                };
                if (asksTargets) line["targets"] = targets;
                sink.Emit("bridge.fan_in", line);
                var joined = await CallAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(host.Options.Pool),
                    ElsaInstanceId = fanIn.ElsaInstanceId,
                    BookmarkToken = fanIn.BookmarkToken,
                    StepSeq = (uint)(interactions + 1),
                    StageId = fanIn.StageId,
                    Receipt = FanInReceipt(fanIn, targets),
                    Children = fanIn.Children,
                }, ct)).ConfigureAwait(false);
                interactions++;
                if (joined is null) return new Result("aborted", null, interactions);
                await DirectedAsync(joined, root: fanIn.ElsaInstanceId == _rootId, ct).ConfigureAwait(false);
                if (!joined.Ok) return Failed(joined, interactions);
                last = joined.Value!;
                continue;
            }
            if (next is null)
            {
                return last?.ElsaInstanceId == _rootId && IsTerminal(last.Decision)
                    ? new Result("finished", TerminalOf(last.Decision), interactions)
                    : new Result("bridge_error", "the run has no pending step and did not end", interactions);
            }

            var reply = client.Reply(next);
            if (reply is null) return new Result("client_stopped", $"no reply for {next.StageId}", interactions);
            var replyJson = reply.ToJson();
            replyJson["elsa_instance_id"] = next.ElsaInstanceId;
            replyJson["child"] = next.IsChild;
            sink.Emit("client.reply", replyJson);

            if (reply is ClientReply.Answer { Expired: true })
            {
                var expired = await CallAsync(async _ => BrainCellResult<bool>.Success(
                    await host.ExpireWaitAsync(next.ElsaInstanceId, next.BookmarkToken, ct).ConfigureAwait(false))).ConfigureAwait(false);
                if (expired is { Value: false })
                    return new Result("client_stopped", $"the wait at {next.StageId} has no deadline, so it cannot expire", interactions);
                if (expired is not null && next.IsChild)
                {
                    interactions++;
                    last = null;
                    continue;
                }
            }
            var response = reply switch
            {
                ClientReply.Receipt r => await CallAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(host.Options.Pool),
                    ElsaInstanceId = next.ElsaInstanceId,
                    BookmarkToken = next.BookmarkToken,
                    StepSeq = (uint)(interactions + 1),
                    StageId = r.StageId,
                    Receipt = r.Body,
                }, ct)).ConfigureAwait(false),
                // The deadline passed: a repeated start answers where the run is now.
                ClientReply.Answer { Expired: true } => await CallAsync(b => b.StartAsync(request, ct)).ConfigureAwait(false),
                ClientReply.Answer a => await CallAsync(b => b.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = runId,
                    Caller = FlowHost.Caller(host.Options.Pool),
                    ElsaInstanceId = next.ElsaInstanceId,
                    BookmarkToken = next.BookmarkToken,
                    WaitId = a.WaitId,
                    Choice = a.Choice,
                    // The stub stands in for the person.
                    AnsweredBy = AnsweredBy.User,
                    Answer = a.Text,
                }, ct)).ConfigureAwait(false),
                _ => throw new InvalidOperationException(),
            };
            interactions++;
            if (response is null) return new Result("aborted", null, interactions);
            await DirectedAsync(response, root: !next.IsChild, ct).ConfigureAwait(false);
            if (!response.Ok) return Failed(response, interactions);
            last = response.Value!;
        }
        return new Result("max_interactions", $"stopped after {MaxInteractions} replies", interactions);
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

    /// <summary>The target of each child that has one, and the fan-ins that must say how many targets the child listed: from the bridge's answers.</summary>
    private readonly Dictionary<string, string> _targetOf = new(StringComparer.Ordinal);
    private readonly HashSet<string> _countTargets = new(StringComparer.Ordinal);

    /// <summary>What the children did, without a merge conflict: the runner has nothing to bring together.</summary>
    private StepReceipt FanInReceipt(FanIn fanIn, int? targets)
    {
        var items = fanIn.Children.Where(c => _targetOf.ContainsKey(c.ElsaInstanceId)).Select(c => new StepReceiptItem
        {
            Id = _targetOf[c.ElsaInstanceId],
            Status = c.Outcome switch { ChildOutcome.Completed => CatalogTargets.Succeeded, ChildOutcome.Escalated => CatalogTargets.Failed, _ => CatalogTargets.Unknown },
            ReasonCode = c.Outcome switch { ChildOutcome.Completed => null, ChildOutcome.Escalated => "failed", _ => "interrupted" },
        }).ToList();
        return new StepReceipt
        {
            Status = items.All(i => i.Status == CatalogTargets.Succeeded) ? ReceiptStatus.Succeeded : ReceiptStatus.Failed,
            Items = items.Count > 0 ? items : null,
            Targets = targets,
        };
    }

    private sealed record FanIn(string WorkflowId, string ElsaInstanceId, string StageId, string BookmarkToken, List<InternalChildResult> Children);

    /// <summary>What comes next: the directive just returned, else a waiting child's, else the fan-in once every child ended, else the root's.</summary>
    private async Task<(Directive? Directive, FanIn? FanIn)> NextAsync(InternalCellDirectiveResponse? last, string rootId, CancellationToken ct)
    {
        if (last?.Decision is InternalCellDecision.Execute or InternalCellDecision.AwaitHuman)
            return (new Directive(last.ElsaInstanceId, last.BookmarkToken, last.WorkflowId ?? host.Flow.FlowId, last.Decision,
                last.ElsaInstanceId != rootId, last.FlowId, last.FlowVersion), null);

        var active = await host.BridgeAsync(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = FlowHost.Caller(host.Options.Pool) }, ct))
            .ConfigureAwait(false);
        if (!active.Ok) return (null, null);
        var root = active.Value!.Runs.FirstOrDefault(r => r.ElsaInstanceId == rootId);
        if (root is null) return (null, null);
        return await NextOfAsync(root, isChild: false, ct).ConfigureAwait(false);
    }

    /// <summary>What a run waits for: something below it first, then its own fan-in, then its own directive.</summary>
    private async Task<(Directive? Directive, FanIn? FanIn)> NextOfAsync(ActiveRunDto run, bool isChild, CancellationToken ct)
    {
        foreach (var child in run.Children ?? new List<ActiveRunDto>())
            if (await NextOfAsync(child, isChild: true, ct).ConfigureAwait(false) is var below && below != (null, null))
                return below;
        if (run.ChildInstanceIds is { Count: > 0 } ids && await host.ChildOutcomesAsync(ids, ct).ConfigureAwait(false) is { } outcomes)
            return (null, new FanIn(run.WorkflowId, run.ElsaInstanceId, run.StageId, run.BookmarkToken, outcomes));
        return run.Decision is InternalCellDecision.Execute or InternalCellDecision.AwaitHuman
            ? (new Directive(run.ElsaInstanceId, run.BookmarkToken, run.WorkflowId, run.Decision, isChild, run.FlowId, run.FlowVersion), null)
            : (null, null);
    }

    private async Task DirectedAsync(BrainCellResult<InternalCellDirectiveResponse> result, bool root, CancellationToken ct)
    {
        Directed(result, root);
        if (result.Value is { Decision: InternalCellDecision.SpawnSubWorkflows { Body: var spawned } } answer)
        {
            foreach (var child in spawned.ChildStates ?? new())
                if (child.Target is { } target) _targetOf[child.ChildRunId] = target;
            if (spawned.CountTargets == true) _countTargets.Add(answer.BookmarkToken);
        }
        if (views && result.Ok)
            View("bridge.active", await host.BridgeAsync(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = FlowHost.Caller(host.Options.Pool) }, ct)).ConfigureAwait(false));
    }

    private void View<T>(string type, BrainCellResult<T> result) => sink.Emit(type, result.Ok
        ? new JsonObject { ["response"] = JsonNode.Parse(BrainCellWire.Serialize(result.Value!)) }
        : new JsonObject { ["error"] = new JsonObject { ["status"] = result.StatusCode, ["code"] = result.Error } });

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
        InternalCellDecision.NotDelivered n => n.Body is null ? "not_delivered" : $"not_delivered:{n.Body.ReasonCode}",
        InternalCellDecision.Escalate e => $"escalate:{e.Directive.ReasonCode}",
        InternalCellDecision.Halt h => $"halt:{JsonSerializer.SerializeToNode(h.Reason.Code, BrainCellWire.Options)}",
        _ => decision.Kind,
    };

    /// <summary>The bridge <c>workflow_id</c> a client starts the flow with, or null when it is not a root.</summary>
    public static string? RootWorkflowIdFor(string flowId)
    {
        var legacy = ElsaBrainCellBridgeService.RootWorkflows.FirstOrDefault(kv => kv.Value == flowId).Key;
        if (legacy is not null) return legacy;
        return BrainCellFlowRegistry.Default.IsRegisteredRoot(flowId) ? flowId : null;
    }
}
