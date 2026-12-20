using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.FlowRunner;

/// <summary>
/// The dry-run client: every AI turn and every Desktop action is stubbed. An <c>execute</c>
/// directive gets a succeeded receipt that passes every gate (tests, lint, review, acceptance,
/// the expected outcome for git stages); an <c>await_human</c> directive gets its first option,
/// or a short answer when it has none. Nothing leaves the process.
/// </summary>
public sealed class StubClient : IStepClient
{
    public ClientReply? Reply(Directive directive) => directive.Decision switch
    {
        InternalCellDecision.Execute e => new ClientReply.Receipt(e.Step.StageId, SucceededReceipt(e.Step.StageId)),
        InternalCellDecision.AwaitHuman h => new ClientReply.Answer(
            h.Wait.StageId, h.Wait.WaitId,
            ChoiceFor(h.Wait),
            h.Wait.Options.Count > 0 ? null : "Proceed with the defaults."),
        _ => null,
    };

    /// <summary>Options that end the run when an escalation offers them.</summary>
    private static readonly string[] StopChoices = { "abort", "stop", "cancel", "decline" };

    /// <summary>
    /// The first option, except at an escalation: a stub receipt carries no stage-specific fields
    /// (triage, requirements, coding checks), so a stage that needs them escalates, and retrying
    /// would loop. There the stub stops the run (the stop option, else the last one).
    /// </summary>
    private static string? ChoiceFor(InternalAwaitHuman wait)
    {
        if (wait.Options.Count == 0) return null;
        if (wait.Kind != HumanWaitKind.Escalation) return wait.Options[0].Id;
        return wait.Options.FirstOrDefault(o => StopChoices.Contains(o.Id, StringComparer.Ordinal))?.Id ?? wait.Options[^1].Id;
    }

    public static StepReceipt SucceededReceipt(string stageId) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Outcome = stageId switch
        {
            "stage" => "staged",
            "hygiene-check" => "clean",
            "commit" => "committed",
            "push" => "pushed",
            "propose" => "proposed",
            "apply" => "applied",
            _ => null,
        },
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('0', 64), ByteLen = 0, Summary = "stub" } },
        TestsPassed = true,
        LintPassed = true,
        ReviewApproved = true,
        Changed = stageId != DesktopCyclePolicy.Sync, // at sync, changed means the base moved: verify again
        ActionOutcome = ActionOutcome.Done,
        Acceptance = new AcceptanceCounts { Criteria = 1, Met = 1, Unmet = 0, Untested = 0 },
    };
}

/// <summary>
/// The sandbox client: replies come from a script file, in order. Each reply names the stage it
/// is for; a reply for another stage than the directive's stops the run (<c>script.mismatch</c>),
/// and so does running out of replies.
/// </summary>
/// <remarks>
/// Script file (JSON):
/// <code>
/// {
///   "start": { "title": "…", "labels": ["fanout:2"], "protocol_version": "v3", "capabilities": [], "trigger": null },
///   "replies": [
///     { "kind": "receipt", "stage_id": "plan", "receipt": { "status": "succeeded", … } },
///     { "kind": "answer", "stage_id": "approve", "choice": "approve" }
///   ]
/// }
/// </code>
/// A receipt is the bridge's <c>StepReceipt</c> wire shape. An answer's <c>wait_id</c> may be
/// left out: it is taken from the directive.
/// </remarks>
public sealed class ScriptClient(IReadOnlyList<ClientReply> replies, EventSink sink) : IStepClient
{
    private int _next;

    public static (StartSpec Start, List<ClientReply> Replies) Load(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("a script is a JSON object");
        var replies = (root["replies"] as JsonArray ?? throw new FormatException("a script needs a replies array"))
            .Select(n => ClientReply.FromJson(n as JsonObject ?? throw new FormatException("each reply is an object")))
            .ToList();
        return (StartSpec.FromJson(root["start"] as JsonObject), replies);
    }

    public ClientReply? Reply(Directive directive)
    {
        if (_next >= replies.Count) return null;
        var reply = replies[_next];
        var matches = reply switch
        {
            ClientReply.Receipt r => directive.Decision is InternalCellDecision.Execute && r.StageId == directive.StageId,
            ClientReply.Answer a => directive.Decision is InternalCellDecision.AwaitHuman && a.StageId == directive.StageId,
            _ => false,
        };
        if (!matches)
        {
            sink.Emit("script.mismatch", new JsonObject
            {
                ["reply_index"] = _next,
                ["expected_stage"] = directive.StageId,
                ["expected_kind"] = directive.Decision is InternalCellDecision.Execute ? "receipt" : "answer",
                ["script"] = reply.ToJson(),
            });
            return null;
        }
        _next++;
        // A recorded wait id belongs to the recorded run: answer this run's wait.
        return reply is ClientReply.Answer answer && directive.Decision is InternalCellDecision.AwaitHuman h
            ? answer with { WaitId = h.Wait.WaitId }
            : reply;
    }
}
