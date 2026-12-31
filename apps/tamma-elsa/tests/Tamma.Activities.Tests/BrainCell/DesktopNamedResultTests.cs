using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using I = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Results a client names with a fixed word: where each of them leads.</summary>
[TestFixture]
public class DesktopNamedResultTests
{
    private const string ChecksFailed = "git_action.premerge_failed";
    private const string CommitLost = "git_action.commit_lost";
    private const string Changed = "verify_gate.changed_checkout";
    private const string Orchestrator = "orchestrator";

    // ── the check before a delivery did not pass ────────────────────────

    [TestCase(I.Push)]
    [TestCase(I.OpenPr)]
    [TestCase(I.Merge)]
    public void A_change_that_fails_the_check_before_delivery_is_repaired_and_goes_the_whole_way_again(string stage)
    {
        var s = Fail(Cycle(stage), ChecksFailed);
        (s.Stage, s.PendingWait).Should().Be((I.Repair, null));
        I.StepFor(s).Brief.Should().Contain("check before the delivery").And.Contain("Nothing was delivered");

        s = Ok(s, I.Repair);
        s = I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
        s = Ok(s, I.Sync);
        s.Stage.Should().Be(I.Review, "the repaired change is reviewed too");
    }

    [Test]
    public void A_check_before_delivery_that_keeps_failing_is_asked_about_under_the_word_the_client_knows()
    {
        var s = Cycle(I.Push);
        var repairs = 0;
        while ((s = Fail(s with { Stage = I.Push }, ChecksFailed)).PendingWait is null && repairs < 20) repairs++;
        repairs.Should().Be(I.MaxRetriesFor(I.Verify));
        s.PendingWait!.ReasonCode.Should().Be("done_checks_failed");
        s.PendingWait.PersonOnly.Should().BeTrue();
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        var goesOn = I.ApplyHumanResponse(s, false, "retry", "The licence header is missing.");
        goesOn.Stage.Should().Be(I.Repair);
        I.StepFor(goesOn).Brief.Should().Contain("The licence header is missing.");

        // Straight after the answer it is asked at once, and still under that word: only there does the client show what is missing.
        var again = Fail(goesOn with { Stage = I.Push }, ChecksFailed);
        again.PendingWait!.ReasonCode.Should().Be("done_checks_failed");
        again.PendingWait.PersonOnly.Should().BeTrue();

        I.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();
    }

    [Test]
    public void The_repair_is_told_what_it_repairs()
    {
        var goal = I.StepFor(Fail(Cycle(I.Push), ChecksFailed)).Brief;
        goal.Should().Contain("Repair exactly what").And.NotContain("Verification failed.");
        I.StepFor(I.Advance(Cycle(I.Verify), W.OutcomeNeedsRevision, """{"status":"needs_revision","tests_passed":false}""")).Brief.Should().Contain("Verification failed.");
    }

    [Test]
    public void A_push_the_person_declined_stays_declined_after_a_repair_at_the_merge()
    {
        // At the merge without a pull request: the push or the pull request was declined before.
        var s = Fail(Cycle(I.Merge) with { AcceptanceSupported = true }, ChecksFailed);
        s = Ok(s, I.Repair);
        s = I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
        s = Ok(Ok(s, I.Sync), I.Review);
        s = I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","acceptance":{"criteria":1,"met":1,"unmet":0,"untested":0}}""");
        s.Stage.Should().Be(I.Merge);
        // With a pull request open, the way over the push is the one that was allowed.
        Fail(Cycle(I.Merge) with { DeliveredViaPr = true }, ChecksFailed).LocalDeliveryOnly.Should().BeFalse();
    }

    // ── a base branch that conflicts ────────────────────────────────────

    private const string Conflict = "git_action.sync_conflict";

    private static DesktopCycleState Conflicts(DesktopCycleState s) => I.Advance(s, W.OutcomeBlocked, JsonSerializer.Serialize(new { status = "blocked", notes = Conflict }));

    [TestCase("Keep our column names.")]
    [TestCase(null)]
    public void A_conflict_with_the_base_is_named_and_the_answer_goes_to_the_repair(string? words)
    {
        var s = Conflicts(Cycle(I.Sync));
        s.PendingWait!.Question.Should().Contain("conflict").And.Contain("base branch");
        (s.PendingWait.ReasonCode, s.PendingWait.PersonOnly).Should().Be(("blocked", true));
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        var goesOn = I.ApplyHumanResponse(s, false, "retry", words);
        goesOn.Stage.Should().Be(I.Repair, "the conflict is resolved before the next sync");
        var brief = I.StepFor(goesOn).Brief;
        brief.Should().Contain("Merge the base branch in").And.Contain(words ?? "If the person wrote something about it").And.NotContain("Verification failed.").And.NotContain(Conflict);

        // The resolved work is verified, synced and reviewed like any other.
        var after = Ok(goesOn, I.Repair);
        after = I.Advance(after, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
        Ok(after, I.Sync).Stage.Should().Be(I.Review);

        var again = Conflicts(after);
        again.PendingWait!.Question.Should().Contain("again right after your answer");
        again.PendingWait.PersonOnly.Should().BeTrue();
        I.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();
    }

    [Test]
    public void A_conflict_the_person_resolved_by_hand_leaves_the_repair_nothing_to_commit()
    {
        var goesOn = I.ApplyHumanResponse(Conflicts(Cycle(I.Sync)), false, "retry", "I merged it myself.");
        Fail(goesOn, "git_action.nothing_to_commit").Stage.Should().Be(I.Verify);
        // Any other repair that commits nothing did not do its work.
        Fail(Fail(Cycle(I.Push), ChecksFailed), "git_action.nothing_to_commit").Stage.Should().Be(I.Repair);
    }

    /// <summary>Exercise the v0.1.85 conflict receipt followed by a successful repair receipt with unchanged files.</summary>
    [TestCase(W.OutcomeSucceeded, """{"status":"succeeded","action_outcome":"done"}""")]
    [TestCase(W.OutcomeSucceeded, """{"status":"succeeded"}""")]
    [TestCase(W.OutcomeFailed, """{"status":"failed","notes":"git_action.nothing_to_commit"}""")]
    public void A_conflict_that_is_still_there_after_a_repair_is_asked_about_each_time_and_nothing_is_delivered(string repaired, string repair)
    {
        const string conflict = """{"status":"blocked","changed":false,"notes":"git_action.sync_conflict"}""";
        var s = I.Advance(Cycle(I.Sync), W.OutcomeBlocked, conflict);
        for (var round = 0; round < 20; round++)
        {
            s.PendingWait!.PersonOnly.Should().BeTrue("only the person starts another round");
            s.PendingWait.Question.Should().Contain("Nothing was merged");
            I.ApplyHumanResponse(s, false, "retry", "Go on.", Orchestrator).PendingWait.Should().NotBeNull("nobody else can start one");
            I.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();

            s = I.ApplyHumanResponse(s, false, "retry", "Keep our column names.");
            s.Stage.Should().Be(I.Repair);
            s = I.Advance(s, repaired, repair);
            s.Stage.Should().Be(I.Verify);
            s = I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
            s.Stage.Should().Be(I.Sync, "a repair that says it is done does not count as a merged base");
            s = I.Advance(s, W.OutcomeBlocked, conflict);
            s.PendingWait!.Question.Should().Contain("did not bring the base branch in").And.Contain("Resolve it on this computer");
        }

        // The person merges the base by hand, and the next sync has no conflict.
        s = I.Advance(I.ApplyHumanResponse(s, false, "retry", "I merged it myself."), repaired, repair);
        s = I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
        I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","action_outcome":"done","changed":false}""").Stage.Should().Be(I.Review);
    }

    [Test]
    public void A_repair_after_a_conflict_that_keeps_failing_ends_in_a_question()
    {
        foreach (var at in new[] { I.Repair, I.Verify })
        {
            var s = I.ApplyHumanResponse(Conflicts(Cycle(I.Sync)), false, "retry", null);
            var steps = 0;
            for (; s.PendingWait is null && steps < 40; steps++)
            {
                s.Stage.Should().NotBe(I.Review, "the base is not in");
                s = s.Stage == at ? I.Advance(s, W.OutcomeFailed, """{"status":"failed","tests_passed":false,"notes":"it failed"}""")
                    : s.Stage == I.Sync ? Conflicts(s)
                    : I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
            }
            s.PendingWait.Should().NotBeNull();
            steps.Should().BeLessThan(20);
        }
    }

    // ── a debug run the person stopped ──────────────────────────────────

    /// <summary>Exercise the v0.1.85 receipts of a coding run whose debug run ended.</summary>
    [Test]
    public void A_debug_run_that_ended_without_a_cause_leaves_the_coding_run_with_the_person()
    {
        var s = Coding(C.Green);
        var answers = 0;
        for (var steps = 0; steps < 200 && answers < 12; steps++)
        {
            if (s.PendingWait is { } wait)
            {
                wait.Options.Select(o => o.Id).Should().Contain(new[] { "retry", "abort" });
                C.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();
                s = C.ApplyHumanResponse(s, false, "retry", null);
                s.PendingWait.Should().BeNull("one answer is enough to go on");
                answers++;
                steps = 0;
                continue;
            }
            steps.Should().BeLessThan(12, "without an answer the attempts run out");
            s = s.Stage == C.Design
                ? s with { Stage = C.Green }
                : C.Advance(s, W.OutcomeNeedsRevision, """{"status":"needs_revision","tests_passed":false,"notes":"2 tests fail"}""");
        }
        answers.Should().Be(12);
    }

    [Test]
    public void A_debugging_part_that_was_stopped_is_asked_about_once_and_not_started_again()
    {
        var parent = Coding(C.Debug) with { DebugAvailable = true };
        var stopped = JsonSerializer.Serialize(new[] { new DesktopChildResult("debug-1", "halted", ReasonCode: "cancelled", Message: "Cancelled by the user.") }, DesktopStepMailbox.Json);

        var s = C.Advance(parent, W.OutcomeBlocked, null, stopped);

        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("debugging was stopped");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        C.ApplyHumanResponse(s, false, "retry", null, Orchestrator).PendingWait.Should().NotBeNull();
        C.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();
        var goesOn = C.ApplyHumanResponse(s, false, "retry", "The parser drops the last row.");
        (goesOn.Stage, goesOn.PendingWait).Should().Be((C.Green, null));
        C.StepFor(goesOn).Brief.Should().Contain("The parser drops the last row.");

        // Any other end goes on as before.
        C.Advance(parent, W.OutcomeBlocked, null, stopped.Replace("cancelled", "wait_expired")).Stage.Should().Be(C.Debug);
    }

    [Test]
    public void Another_blocked_sync_goes_as_before()
    {
        var s = I.Advance(Cycle(I.Sync), W.OutcomeBlocked, """{"status":"blocked","notes":"git_action.no_workspace"}""");
        s.PendingWait!.PersonOnly.Should().BeFalse();
        I.ApplyHumanResponse(s, false, "retry", null).Stage.Should().Be(I.Verify);
    }

    [Test]
    public void Another_failed_push_goes_as_before()
    {
        var s = Fail(Cycle(I.Push), "git_action.failed");
        s.Stage.Should().Be(I.Push);
        Fail(s, "git_action.failed").PendingWait!.ReasonCode.Should().Be("step_failed");
        // Only the exact word counts, not a text that has it in it.
        Fail(Cycle(I.Push), "The hook printed git_action.premerge_failed_x").Stage.Should().Be(I.Push);
        Fail(Cycle(I.Push), "git_action.no_remote; " + ChecksFailed).Stage.Should().Be(I.Repair, "a receipt may carry several words");
    }

    // ── a commit the branch no longer has ───────────────────────────────

    [TestCase(I.Implement)]
    [TestCase(I.Repair)]
    public void A_lost_commit_is_the_persons_question_at_once(string stage)
    {
        var s = Fail(Cycle(stage), CommitLost);
        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("no longer has a commit");
        I.ApplyHumanResponse(s, false, "retry", null).Stage.Should().Be(stage);
        I.ApplyHumanResponse(s, false, "abort", null).IsTerminal.Should().BeTrue();
    }

    [Test]
    public void A_lost_commit_in_a_part_is_the_persons_question_in_the_issue()
    {
        var part = C.Advance(Coding(C.Green, child: true), W.OutcomeFailed, Failed(CommitLost));
        (part.Stage, part.ReasonCode).Should().Be((C.Escalate, "commit_lost"));
        AskedAfter(part).PersonOnly.Should().BeTrue();
    }

    [Test]
    public void A_part_whose_files_kept_changing_is_the_persons_question_in_the_issue()
    {
        var part = Coding(C.Verify, child: true) with { RefactorDone = true };
        for (var i = 0; i < 4; i++) part = C.Advance(part, W.OutcomeFailed, Failed(Changed));
        part.ReasonCode.Should().Be("changed_checkout");
        AskedAfter(part).PersonOnly.Should().BeTrue();
    }

    [Test]
    public void The_question_about_such_a_part_comes_before_the_one_about_another_part()
    {
        var lost = C.TerminalDirective(C.Advance(Coding(C.Green, child: true), W.OutcomeFailed, Failed(CommitLost)));
        var issue = I.Advance(AtParts(), W.OutcomeFailed, null, JsonSerializer.Serialize(new[]
        {
            new DesktopChildResult("coding-1", "escalated", ReasonCode: "blocked", Message: "The green step is blocked.", StageId: C.Green),
            new DesktopChildResult("coding-2", "escalated", ReasonCode: lost.ReasonCode, Message: lost.Message, StageId: lost.StageId, NeedsPerson: lost.NeedsPerson),
        }, DesktopStepMailbox.Json));
        issue.PendingWait!.Question.Should().Contain("commit_lost");
        issue.PendingWait.PersonOnly.Should().BeTrue();
    }

    [Test]
    public void A_subtask_hands_a_lost_commit_and_files_that_keep_changing_to_the_person()
    {
        var subtask = I.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", isChild: true, protocolVersion: "v2");
        I.TerminalDirective(Fail(subtask, CommitLost)).NeedsPerson.Should().BeTrue();
        var s = subtask with { Stage = I.Verify };
        while (!s.IsTerminal) s = Fail(s, Changed);
        I.TerminalDirective(s).NeedsPerson.Should().BeTrue();
    }

    [Test]
    public void A_lost_commit_in_coding_and_debugging_is_the_persons_question_at_once()
    {
        var coding = C.Advance(Coding(C.Green), W.OutcomeFailed, Failed(CommitLost));
        coding.PendingWait!.PersonOnly.Should().BeTrue();
        C.ApplyHumanResponse(coding, false, "retry", null).Stage.Should().Be(C.Green);

        var debug = D.Advance(D.Initial() with { Stage = D.Fix }, W.OutcomeFailed, Failed(CommitLost));
        debug.PendingWait!.PersonOnly.Should().BeTrue();
        D.ApplyHumanResponse(debug, false, D.ChoiceRetry, null).Stage.Should().Be(D.Fix);
    }

    // ── files that changed while the checks ran ─────────────────────────

    [Test]
    public void Files_that_changed_during_the_checks_are_checked_again_and_not_repaired()
    {
        var s = Cycle(I.Verify);
        for (var i = 0; i < I.MaxRetriesFor(I.Verify); i++)
        {
            s = Fail(s, Changed);
            (s.Stage, s.PendingWait).Should().Be((I.Verify, null));
            I.StepFor(s).Brief.Should().Contain("files changed while the checks ran");
        }
        s = Fail(s, Changed);
        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("files changed while the checks ran");
        I.ApplyHumanResponse(s, false, "retry", null).Stage.Should().Be(I.Verify, "there is nothing to repair");
    }

    [Test]
    public void The_same_in_the_coding_part_and_it_spends_no_attempt_of_the_developer()
    {
        var s = Coding(C.Verify) with { RefactorDone = true };
        var turns = 0;
        while ((s = C.Advance(s, W.OutcomeFailed, Failed(Changed))).PendingWait is null && turns < 20)
        {
            turns++;
            s.Stage.Should().Be(C.Verify);
            s.Attempts.Should().NotContainKey(C.Green).And.NotContainKey(C.GreenFailures);
        }
        turns.Should().Be(3);
        s.PendingWait!.PersonOnly.Should().BeTrue();
        C.ApplyHumanResponse(s, false, "retry", null).Stage.Should().Be(C.Verify);

        var part = Coding(C.Verify, child: true) with { RefactorDone = true };
        for (var i = 0; i < 4; i++) part = C.Advance(part, W.OutcomeFailed, Failed(Changed));
        (part.Stage, part.ReasonCode).Should().Be((C.Escalate, "changed_checkout"));
    }

    [Test]
    public void Only_checks_disturbed_in_a_row_are_counted()
    {
        var cycle = Fail(Fail(Fail(Cycle(I.Verify), Changed), Changed), Changed);
        cycle = I.Advance(cycle, W.OutcomeNeedsRevision, """{"status":"needs_revision","tests_passed":false,"notes":"2 tests fail"}""");
        cycle = Ok(cycle, I.Repair);
        Fail(cycle, Changed).PendingWait.Should().BeNull("a result that counted came in between");

        var passed = I.Advance(Fail(Fail(Fail(Cycle(I.Verify), Changed), Changed), Changed), W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":true,"lint_passed":true}""");
        Fail(passed with { Stage = I.Verify }, Changed).PendingWait.Should().BeNull();

        var coding = Coding(C.Verify) with { RefactorDone = true };
        for (var i = 0; i < 3; i++) coding = C.Advance(coding, W.OutcomeFailed, Failed(Changed));
        coding = C.Advance(coding, W.OutcomeNeedsRevision, """{"status":"needs_revision","tests_passed":false,"notes":"2 tests fail"}""");
        coding.Stage.Should().Be(C.Green);
        C.Advance(coding with { Stage = C.Verify }, W.OutcomeFailed, Failed(Changed)).PendingWait.Should().BeNull();
    }

    [Test]
    public void Checks_that_ran_and_failed_still_go_to_repair()
    {
        I.Advance(Cycle(I.Verify), W.OutcomeNeedsRevision, """{"status":"needs_revision","tests_passed":false,"notes":"2 tests fail"}""").Stage.Should().Be(I.Repair);
        // The files changed, so what the checks found then says nothing.
        I.Advance(Cycle(I.Verify), W.OutcomeFailed, """{"status":"failed","tests_passed":false,"notes":"verify_gate.changed_checkout"}""").Stage.Should().Be(I.Verify);
    }

    // ── a person's words ────────────────────────────────────────────────

    [Test]
    public void A_root_cause_from_a_person_reaches_the_next_step_whole()
    {
        var cause = string.Concat(Enumerable.Range(0, 500).Select(i => $"w{i:0000} "))[..3_000].Trim();
        var asked = Coding(C.Green) with
        {
            WaitSeq = 1,
            PendingWait = new PendingHumanWait
            {
                WaitId = "wait-green-1", Kind = "escalation", Purpose = WaitPurposes.TechnicalStop, ReasonCode = "needs_debug", OriginalReasonCode = "needs_debug", Question = "?",
                Options = new[] { new DesktopWaitOption("retry", "r"), new DesktopWaitOption("abort", "a") },
            },
        };
        C.StepFor(C.ApplyHumanResponse(asked, false, "retry", cause)).Brief.Should().Contain(cause);
        C.ApplyHumanResponse(asked, false, "retry", cause, Orchestrator).LastNotes!.Length.Should().BeLessThan(2_100, "only a person's words are kept whole");
    }

    // ── the list both sides share ───────────────────────────────────────

    [Test]
    public void Every_word_a_client_can_send_has_a_rule_or_a_reason_for_having_none()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "client-result-words.v1.json");
        var words = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("words").EnumerateArray()
            .ToDictionary(w => w.GetProperty("word").GetString()!, w => w);

        words.Where(w => w.Value.GetProperty("rule").GetBoolean()).Select(w => w.Key).Should().BeEquivalentTo(DesktopResultWords.WithARule);
        foreach (var (word, entry) in words.Where(w => !w.Value.GetProperty("rule").GetBoolean()))
            entry.GetProperty("why").GetString().Should().NotBeNullOrWhiteSpace(word);
    }

    private static readonly string[] BesideASuccess =
    {
        "applied", "approved", "clean", "committed", "fixed", "git_action.local_branch_ready", "git_action.merged_locally_no_pr",
        "git_action.no_remote", "hash_changed", "hash_missing", "no-remote", "not-needed", "not-requested", "nothing-to-commit",
        "nothing-to-propose", "output_invalid", "proposed", "pushed", "reported", "staged",
    };

    [Test]
    public void Every_word_is_judged_by_itself_whatever_stands_beside_it()
    {
        var words = ReleasedClientWords.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        BesideASuccess.Should().BeSubsetOf(words);
        foreach (var word in words.Append("git_action.a_new_word").Append("a_new_word"))
        {
            var refuses = !BesideASuccess.Contains(word);
            foreach (var notes in new[] { word, $"{word}; git_action.no_remote", $"git_action.no_remote; {word}", $"pushed;{word}", $"All of it is done.; {word}", $"{word}; All of it is done." })
                DesktopResultWords.DenySuccess(notes).Should().Be(refuses, notes);
            DesktopResultWords.DenySuccess($"It is in {word} form.").Should().BeFalse("free text says nothing either way");
        }
        DesktopResultWords.DenySuccess("all-checks-ran").Should().BeFalse("a note in one hyphenated word is free text");
        DesktopResultWords.DenySuccess(null).Should().BeFalse();
    }

    /// <summary>Copied from the client's source, not from the list it is compared with.</summary>
    private const string ReleasedClientWords = """
        applied approved blocked-secret cancelled clean committed declined done_facts.unsupported existing_tests_edited failed
        file_issue.failed file_issue.invalid_call file_issue.no_permission file_issue.no_token fixed gaps-found git_action.commit_lost
        git_action.failed git_action.local_branch_ready git_action.merged_locally_no_pr git_action.no_executor git_action.no_remote
        git_action.no_workspace git_action.nothing_to_commit git_action.premerge_failed git_action.requires_approval
        git_action.sync_conflict governance.denied hash_changed hash_missing hygiene_action.unsupported inputs.invalid_reads_stages
        inputs.missing inputs.stage_missing inputs.stage_truncated mcp_tool.no_executor mcp_tool.not_approved needs-you no-remote
        no_base_commit not-needed not-requested nothing-to-commit nothing-to-propose output_invalid project_probe.unsupported
        prompt.template_invalid proposed provider_turn.failed provider_turn.invalid_tool_allowlist provider_turn.invalid_turn_budget
        provider_turn.no_executor provider_turn.no_provider_hub provider_turn.no_route provider_turn.no_workspace
        provider_turn.restrictions_unenforced provider_turn.tool_unavailable provider_turn.unknown_skill pushed reported
        review.missing_verdict review_diff_unreadable review_partial seats.invalid_directive secret-staged secret-tracked
        secret-tracked-rotate skipped staged step.failed tracker_action.denied tracker_action.failed tracker_action.unknown_action
        tracker_action.unsupported unsupported verify_gate.cancelled verify_gate.changed_checkout verify_gate.no_executor
        verify_gate.no_workspace verify_gate.unknown_check waiting-approval
        """;

    [Test]
    public void The_list_has_every_word_the_released_client_can_send()
    {
        // receipt_reason in tamma-desktop v0.1.85, the outcomes of its hygiene steps included.
        var path = Path.Combine(AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "client-result-words.v1.json");
        var words = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("words").EnumerateArray().Select(w => w.GetProperty("word").GetString()!).ToList();
        words.Should().OnlyHaveUniqueItems().And.BeInAscendingOrder(StringComparer.Ordinal).And.BeEquivalentTo(ReleasedClientWords.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static string Failed(string notes) => JsonSerializer.Serialize(new { status = "failed", notes });

    private static DesktopCycleState Fail(DesktopCycleState s, string notes) => I.Advance(s, W.OutcomeFailed, Failed(notes));

    private static DesktopCycleState Ok(DesktopCycleState s, string stage)
    {
        s.Stage.Should().Be(stage);
        return I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded"}""");
    }

    private static DesktopCycleState Cycle(string stage)
        => I.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false, protocolVersion: "v2") with { Stage = stage };

    private static DesktopCycleState AtParts()
        => I.Initial("""{"title":"Add CSV export","labels":["tamma:feature"]}""", false, protocolVersion: "v2") with { Stage = I.Implement };

    /// <summary>The question of the issue after <paramref name="part"/> ended, read from what the part hands up.</summary>
    private static PendingHumanWait AskedAfter(DesktopCodingState part)
    {
        var end = C.TerminalDirective(part);
        var issue = I.Advance(AtParts(), W.OutcomeFailed, null, JsonSerializer.Serialize(new[]
        {
            new DesktopChildResult("coding-1", C.ChildOutcomeOf(part), ReasonCode: end.ReasonCode, Message: end.Message, StageId: end.StageId, NeedsPerson: end.NeedsPerson),
        }, DesktopStepMailbox.Json));
        end.NeedsPerson.Should().BeTrue();
        issue.PendingWait!.ReasonCode.Should().Be("child_escalated");
        return issue.PendingWait;
    }

    private static DesktopCodingState Coding(string stage, bool child = false)
        => C.Initial("""{"title":"Add CSV export","labels":["tamma:feature"]}""", child, "v2") with
        {
            Stage = stage, RedTestsSha256 = new string('a', 64), TestsWritten = 2, RedTestsFailed = 2,
        };
}
