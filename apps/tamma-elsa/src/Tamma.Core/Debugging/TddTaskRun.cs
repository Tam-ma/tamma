using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Core.Redaction;

namespace Tamma.Core.Debugging;

/// <summary>
/// The rules of the <c>tdd-cycle</c> workflow: one task is one agent run on the task's branch,
/// and it counts only when the branch head moved to a new commit and CI passed on exactly that
/// commit. What the agent says about its own work is never enough. No I/O.
/// </summary>
public static class TddTaskRun
{
    /// <summary>Why a cycle did not succeed (its <c>finishReason</c> output).</summary>
    public static class Reason
    {
        public const string NoBranch = "no-branch";
        public const string BranchUnreadable = "branch-unreadable";
        public const string RunFailed = "run-failed";
        public const string RunNotFinished = "run-not-finished";
        public const string StoppedByPerson = "stopped-by-person";
        public const string ResultMissing = "result-missing";
        public const string NothingPushed = "nothing-pushed";
        public const string HeadMismatch = "head-mismatch";
        public const string TestsFailed = "tests-failed";
        public const string TestsNotRun = "tests-not-run";
        public const string CiShaMismatch = DebugFixRun.Reason.CiShaMismatch;
        public const string CiUnsupported = DebugFixRun.Reason.CiUnsupported;
        /// <summary>The retry loop started with a failure its caller already had.</summary>
        public const string EarlierFailure = "earlier-failure";
        /// <summary>The cycle ended without a result.</summary>
        public const string NoResult = "tdd-no-result";
    }

    private const int MaxFailureChars = 8_000;
    private const int MaxDiagnosisChars = 8_000;

    /// <summary>
    /// Another agent run can help only when the last one failed, pushed nothing usable, or its
    /// commit failed the tests. Everything else needs a person or a working platform.
    /// </summary>
    public static bool IsRetryable(string? reason) =>
        reason is Reason.RunFailed or Reason.ResultMissing or Reason.NothingPushed or Reason.HeadMismatch or Reason.TestsFailed;

    /// <summary>
    /// The run's plan: the task itself (its JSON object, or its text as <c>description</c>) and,
    /// on a retry, what failed before and the diagnosis of it. Data only; the instructions are
    /// the stored prompt's.
    /// </summary>
    public static string PlanJson(string? task, string? failure, string? diagnosisJson)
    {
        var plan = Parse(task) as JsonObject ?? new JsonObject { ["description"] = task?.Trim() ?? "" };
        if (!string.IsNullOrWhiteSpace(failure))
        {
            var previous = new JsonObject { ["failure"] = Evidence(failure, MaxFailureChars) };
            // Best first; whole hypotheses only, as many as fit.
            var hypotheses = new JsonArray();
            foreach (var hypothesis in Parse(CredentialRedactor.RedactJsonStrings(diagnosisJson)) as JsonArray ?? [])
            {
                hypotheses.Add(hypothesis?.DeepClone());
                if (hypotheses.ToJsonString().Length <= MaxDiagnosisChars) continue;
                hypotheses.RemoveAt(hypotheses.Count - 1);
                break;
            }
            if (hypotheses.Count > 0) previous["diagnosis"] = hypotheses;
            plan["previousAttempt"] = previous;
        }
        return plan.ToJsonString();
    }

    /// <summary>True when the task has nothing to do in it: an agent must not guess.</summary>
    public static bool HasTask(string? task) =>
        Parse(task) is JsonObject o ? o.Count > 0 : !string.IsNullOrWhiteSpace(task);

    /// <summary>
    /// Did the run leave a new commit on the branch? Null when it did. The two heads are read from
    /// the platform; <paramref name="reportedSha"/> is the commit the run's own result names, empty
    /// when it has none. Without it a moved head proves nothing: someone else may have pushed.
    /// </summary>
    public static string? JudgePush(string? headBefore, string? headAfter, string? reportedSha)
    {
        if (string.IsNullOrWhiteSpace(reportedSha)) return Reason.ResultMissing;
        if (string.IsNullOrWhiteSpace(headBefore) || string.IsNullOrWhiteSpace(headAfter)) return Reason.BranchUnreadable;
        if (DebugFixRun.CiRanOn(headAfter, headBefore)) return Reason.NothingPushed;
        return DebugFixRun.CiRanOn(headAfter, reportedSha) ? null : Reason.HeadMismatch;
    }

    /// <summary>The verdict of CI on the pushed commit. Null when it passed on exactly that commit.</summary>
    public static string? JudgeTests(IDictionary<string, object>? ciOutput, string? pushedSha) =>
        DebugFixRun.Verify(ciOutput, pushedSha) switch
        {
            DebugFixRun.Verification.Verified => null,
            DebugFixRun.Verification.ShaMismatch => Reason.CiShaMismatch,
            DebugFixRun.Verification.Unsupported => Reason.CiUnsupported,
            // A red run on another commit, or a run that never concluded, says nothing about this one.
            _ when !DebugFixRun.CiFailed(ciOutput) => Reason.TestsNotRun,
            _ when !DebugFixRun.CiRanOn(Text(ciOutput, "headSha"), pushedSha) => Reason.CiShaMismatch,
            _ => Reason.TestsFailed,
        };

    /// <summary>
    /// The reason in fixed words, for events, errors and the person. It never has text an agent,
    /// a provider or CI wrote; that is in <see cref="Failure"/>.
    /// </summary>
    public static string Describe(string? reason) => reason switch
    {
        Reason.EarlierFailure => "an earlier run of the task failed",
        Reason.NoResult => "the TDD cycle ended without a result",
        Reason.NoBranch => "no repository, branch or task was given, so there is nothing to work on",
        Reason.BranchUnreadable => "the head of the branch could not be read, so a push could not be checked",
        Reason.RunFailed => "the agent run failed",
        Reason.RunNotFinished => "the agent run timed out or could not be started",
        Reason.StoppedByPerson => "the agent run stopped on a person's answer or a missing program",
        Reason.ResultMissing => "the agent run left no result that names its commit, so a push cannot be shown to be its own",
        Reason.NothingPushed => "the agent run finished but pushed no commit to the branch",
        Reason.HeadMismatch => "the commit the agent run reported is not the head of the branch",
        Reason.TestsFailed => "the tests failed on the pushed commit",
        Reason.TestsNotRun => "CI did not finish on the pushed commit",
        Reason.CiShaMismatch => "CI ran on another commit than the pushed one",
        Reason.CiUnsupported => "the platform cannot run CI, so the pushed commit could not be tested",
        _ => "the TDD cycle failed",
    };

    /// <summary>
    /// The full evidence: the reason, the run's error and what CI said. Only the next agent run and
    /// the diagnosis get it; it is never put in an event or an error.
    /// </summary>
    public static string Failure(string? reason, string? runError = null, string? pushedSha = null,
        IDictionary<string, object>? ciOutput = null)
    {
        var text = Describe(reason);
        if (!string.IsNullOrWhiteSpace(pushedSha)) text += $" ({pushedSha.Trim()})";
        if (!string.IsNullOrWhiteSpace(runError)) text += $": {runError.Trim()}";
        if (reason is Reason.TestsFailed or Reason.TestsNotRun)
            foreach (var key in new[] { "escalationReason", "teachingFeedback", "qualityReport" })
                if (Text(ciOutput, key) is { } value && value.Trim() is not ("" or "null")) text += $"\n{key}: {value.Trim()}";
        return Evidence(text, MaxFailureChars);
    }

    // CI output and agent errors can carry a credential; the dispatch refuses a plan with one.
    private static string Evidence(string? value, int max)
    {
        var text = CredentialRedactor.RedactKeepLines(value)?.Trim() ?? "";
        return text.Length <= max ? text : text[..max];
    }

    private static string? Text(IDictionary<string, object>? output, string key) =>
        output is not null && output.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }
}
