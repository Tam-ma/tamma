using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit tests for Part 2 (<c>check_before_repeat</c>, PR #917):
/// fixed pre-step targets, <c>expected_head_sha</c> proof comparison,
/// <c>after_calls</c> relative receipt call index mapping, and contradictory vs unclear answers.
/// Built with the real <see cref="BrainCellWire.Serialize{T}"/> converter (never hand-crafted wire JSON).
/// </summary>
[TestFixture]
public class CheckBeforeRepeatUnitTests
{
    private const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ShaC = "cccccccccccccccccccccccccccccccccccccccc";
    private const string ShaParent = "1111111111111111111111111111111111111111";
    private const string ShaTree = "2222222222222222222222222222222222222222";

    private static string SerializeStep(InternalStep step) => BrainCellWire.Serialize(step);

    private static JsonElement JsonVal(string s) => JsonDocument.Parse(JsonSerializer.Serialize(s)).RootElement.Clone();
    private static JsonElement JsonVal(long n) => JsonDocument.Parse(n.ToString()).RootElement.Clone();

    [Test]
    public void Point2_Push_PullRequest_Merge_Deploy_proofs_must_match_expected_head_sha()
    {
        // Push step with fixed repository, remote_ref, and expected_head_sha saved before step runs.
        var pushStep = SerializeStep(new InternalStep
        {
            StageId = "push",
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "Push branch",
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.GitAction("push", Params: new Dictionary<string, JsonElement>
                {
                    ["repository"] = JsonVal("Tam-ma/tamma"),
                    ["remote_ref"] = JsonVal("refs/heads/feat/x"),
                    ["expected_head_sha"] = JsonVal(ShaA),
                }),
            },
        });

        var actions = RiskyActionRetryGuard.BuildCheckActions(pushStep, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().ContainSingle();
        actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);

        // Wrong head_sha MUST be rejected (never treated as already_applied!).
        var wrongPush = RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new List<EffectCheckActionResult>
            {
                new()
                {
                    ActionId = actions[0].ActionId,
                    EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                    Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x", HeadSha = ShaB },
                },
            },
        });
        wrongPush.Verdict.Should().NotBe(RiskyRetryVerdict.AlreadyApplied,
            "a push proof whose head_sha differs from expected_head_sha must never prove already_applied");

        // Matching head_sha MUST prove already_applied.
        var goodPush = RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new List<EffectCheckActionResult>
            {
                new()
                {
                    ActionId = actions[0].ActionId,
                    EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                    Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x", HeadSha = ShaA },
                },
            },
        });
        goodPush.Verdict.Should().Be(RiskyRetryVerdict.AlreadyApplied);

        // Merge step with expected_head_sha: proof missing head_sha or mismatched head_sha MUST be rejected!
        var mergeStep = SerializeStep(new InternalStep
        {
            StageId = "merge",
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "Merge PR",
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.GitAction("merge_pull_request", Params: new Dictionary<string, JsonElement>
                {
                    ["repository"] = JsonVal("Tam-ma/tamma"),
                    ["pr_number"] = JsonVal(917),
                    ["expected_head_sha"] = JsonVal(ShaA),
                }),
            },
        });
        var mergeActions = RiskyActionRetryGuard.BuildCheckActions(mergeStep, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        mergeActions.Should().ContainSingle();
        var missingMergeHead = RiskyActionRetryGuard.EvaluateEffectCheckResult(mergeActions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new List<EffectCheckActionResult>
            {
                new()
                {
                    ActionId = mergeActions[0].ActionId,
                    EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                    Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", PrNumber = 917, MergeCommitSha = ShaC },
                },
            },
        });
        missingMergeHead.Verdict.Should().NotBe(RiskyRetryVerdict.AlreadyApplied,
            "a merge proof missing head_sha when expected_head_sha was fixed must be rejected");
    }

    [Test]
    public void Point3_AfterCalls_map_exact_call_index_to_relative_receipt_call_ids()
    {
        // Real wire shape: [ProviderTurn (0), VerifyGate (1), GitAction(commit) (2), GitAction(push) (3)] with after_calls = 2.
        // Desktop reports after calls as relative call-0 (commit) and call-1 (push).
        var stepJson = SerializeStep(new InternalStep
        {
            StageId = "deliver",
            Role = BrainRole.Implementer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "Implement and push",
            AfterCalls = 2,
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, new[] { "read", "grep", "glob" }),
                new ExactCall.VerifyGate("deliver", new[] { "tests" }),
                new ExactCall.GitAction("commit"),
                new ExactCall.GitAction("push"),
            },
        });

        var actions = RiskyActionRetryGuard.BuildCheckActions(stepJson, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().HaveCount(2);
        actions[0].CallIndex.Should().Be(2);
        actions[1].CallIndex.Should().Be(3);

        // Receipt says call-0 (commit) ALREADY reported done, call-1 (push) failed!
        var receiptJson = BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Failed,
            ReasonCode = StepErrorClassifier.Network,
            Calls = new List<StepReceiptCall>
            {
                new() { Id = "call-0", Status = "done" },
                new() { Id = "call-1", Status = "failed" },
            },
        });

        RiskyActionRetryGuard.ReceiptReportedActionDone(receiptJson, actions).Should().BeTrue(
            "call-0 is the relative receipt index for exact_calls[2] (commit), which already reported done");

        // An effect_check_result claiming both are not_applied contradicts call-0 == done and MUST be refused!
        var eval = RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new List<EffectCheckActionResult>
            {
                new() { ActionId = actions[0].ActionId, EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
                new() { ActionId = actions[1].ActionId, EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
            },
        }, receiptJson);
        eval.Verdict.Should().NotBe(RiskyRetryVerdict.VerifiedNotApplied,
            "not_applied for call-0 (exact_calls[2]) contradicts the original receipt that already reported call-0 done");
    }

    [Test]
    public void Point3_ReadOnly_after_call_0_done_does_not_falsely_mark_risky_after_call_1_done()
    {
        // Real wire shape: [ProviderTurn(read) (0), GitAction(hygiene.check, Changes=false) (1), GitAction(push) (2)] with after_calls = 2.
        // call-0 is hygiene.check (read-only), call-1 is push (risky, exact_calls[2]).
        var stepJson = SerializeStep(new InternalStep
        {
            StageId = "check-and-push",
            Role = BrainRole.Implementer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "Check hygiene then push",
            AfterCalls = 2,
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, new[] { "read", "grep", "glob" }),
                new ExactCall.GitAction(RepoGitPolicy.HygieneCheck),
                new ExactCall.GitAction("push"),
            },
        });

        var actions = RiskyActionRetryGuard.BuildCheckActions(stepJson, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().ContainSingle();
        actions[0].CallIndex.Should().Be(2);

        // call-0 (hygiene.check) is done, call-1 (push) failed -> push is NOT done yet!
        var receiptJson = BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Failed,
            ReasonCode = StepErrorClassifier.Network,
            Calls = new List<StepReceiptCall>
            {
                new() { Id = "call-0", Status = "done" },
                new() { Id = "call-1", Status = "failed" },
            },
        });

        RiskyActionRetryGuard.ReceiptReportedActionDone(receiptJson, actions).Should().BeFalse(
            "call-0 is the read-only hygiene.check; push is call-1 which failed");

        var eval = RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new List<EffectCheckActionResult>
            {
                new() { ActionId = actions[0].ActionId, EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
            },
        }, receiptJson);
        eval.Verdict.Should().Be(RiskyRetryVerdict.VerifiedNotApplied);
    }

    [Test]
    public void Point1_Fill_placeholder_objects_in_call_params_are_not_treated_as_literal_targets()
    {
        var fillObj = JsonDocument.Parse("""{"fill": "{prev.branch}"}""").RootElement.Clone();
        var stepJson = SerializeStep(new InternalStep
        {
            StageId = "push",
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "Push",
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.GitAction("push", Params: new Dictionary<string, JsonElement>
                {
                    ["remote_ref"] = fillObj,
                    ["repository"] = JsonVal("Tam-ma/tamma"),
                }),
            },
        });

        var actions = RiskyActionRetryGuard.BuildCheckActions(stepJson, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().ContainSingle();
        actions[0].Target.Should().NotBeNull();
        actions[0].Target!.Repository.Should().Be("Tam-ma/tamma");
        actions[0].Target!.RemoteRef.Should().BeNull("fill templates are resolved locally on Desktop, not literal remote_ref strings");
    }

    [Test]
    public void Point7_Excluded_Desktop_stage_names_with_empty_or_reading_calls_are_still_treated_as_risky()
    {
        // Triage's split.create dispatches by stage_id on Desktop even with empty exact_calls!
        var splitCreate = SerializeStep(new InternalStep
        {
            StageId = DesktopTriagePolicy.CreateChildren,
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "Create child issues",
            ExactCalls = new List<ExactCall>(),
        });
        var decision = RiskyActionRetryGuard.Evaluate(splitCreate, null, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        decision.IsRisky.Should().BeTrue("split.create creates tracker issues on Desktop even with empty exact_calls");
        decision.Verdict.Should().Be(RiskyRetryVerdict.NeedsCheck);
    }

    [Test]
    public void Read_only_flag_never_bypasses_risky_tool_detection_on_provider_turn()
    {
        var stepJson = SerializeStep(new InternalStep
        {
            StageId = "inspect",
            Role = BrainRole.Architect,
            RecommendedTier = ModelTier.Fast,
            Brief = "Inspect",
            ReadOnly = true,
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Fast, new List<string> { "read", "bash" }),
            },
        });

        var actions = RiskyActionRetryGuard.BuildCheckActions(stepJson, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().ContainSingle(a => a.ActionKey == "tool:bash");
    }

    [Test]
    public void Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        string? docPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "brain-cell", "check-before-repeat-contract.md");
            if (File.Exists(candidate))
            {
                docPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        docPath.Should().NotBeNull("docs/brain-cell/check-before-repeat-contract.md must exist");
        var markdown = File.ReadAllText(docPath!);
        var matches = System.Text.RegularExpressions.Regex.Matches(
            markdown,
            @"<!--\s*example:([a-z0-9_]+)\s*-->\s*```json\s*(\{[\s\S]*?\})\s*```",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        matches.Count.Should().BeGreaterThanOrEqualTo(7, "every contract JSON example must be tagged and validated");

        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match m in matches)
            byName[m.Groups[1].Value] = m.Groups[2].Value;

        var checkDecision = BrainCellWire.Deserialize<InternalCellDecision>(byName["decision_check_effect"]);
        var ce = checkDecision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject;
        ce.Check.StageId.Should().Be("push");
        ce.Check.ReasonCode.Should().Be("timeout");
        ce.Check.Actions.Should().ContainSingle();
        ce.Check.Actions[0].Target!.ExpectedHeadSha.Should().Be(ShaA);

        var appliedReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(byName["next_step_effect_check_already_applied"]);
        appliedReq.Receipt.Should().BeNull();
        appliedReq.EffectCheckResult.Should().NotBeNull();
        appliedReq.EffectCheckResult!.Actions.Should().ContainSingle();
        appliedReq.EffectCheckResult.Actions[0].Proof!.HeadSha.Should().Be(ShaA);

        var notAppliedReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(byName["next_step_effect_check_not_applied"]);
        notAppliedReq.Receipt.Should().BeNull();
        notAppliedReq.EffectCheckResult!.Actions[0].EffectStatus.Should().Be(RiskyActionRetryGuard.EffectNotApplied);

        var checkAgainReq = BrainCellWire.Deserialize<InternalCellRespondRequest>(byName["respond_check_again_auto"]);
        checkAgainReq.Choice.Should().Be("check_again");
        checkAgainReq.AnsweredBy.Should().Be(AnsweredBy.Auto);

        var confirmDoneReq = BrainCellWire.Deserialize<InternalCellRespondRequest>(byName["respond_confirm_done_user"]);
        confirmDoneReq.Choice.Should().Be("confirm_done");
        confirmDoneReq.AnsweredBy.Should().Be(AnsweredBy.User);

        var reqEvent = BrainCellWire.Deserialize<RunEventDto>(byName["event_effect_check_requested"]);
        reqEvent.Kind.Should().Be(DesktopRunEventKinds.EffectCheckRequested);
        reqEvent.CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);

        var confEvent = BrainCellWire.Deserialize<RunEventDto>(byName["event_effect_confirmed"]);
        confEvent.Kind.Should().Be(DesktopRunEventKinds.EffectConfirmed);
        confEvent.AnsweredBy.Should().Be(AnsweredBy.User);
        confEvent.CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
    }
}
