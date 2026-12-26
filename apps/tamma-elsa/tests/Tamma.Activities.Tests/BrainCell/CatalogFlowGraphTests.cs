using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit and random-path tests for <see cref="CatalogFlowPolicy.ExportGraph"/>.
/// Uses only small made-up flows; every construct test asserts the COMPLETE route set
/// so invented routes fail just like missing ones.
/// </summary>
[TestFixture]
public class CatalogFlowGraphTests
{
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    private static CatalogFlowSpec Parse(string top, params string[] stages)
        => CatalogFlowPolicy.ParseSpec(Flow(top, stages));

    private static string[] RouteSet(CatalogFlowGraph graph)
        => graph.Routes
            .Select(r => $"{r.From}->{r.To}|{r.Result}|{r.Choice ?? ""}|{r.Actor}|{(r.IsDefault ? "def" : "flow")}"
                + (r.Loop is { } l ? $"|loop:{l.Name}:{(l.Max?.ToString() ?? "open")}:{(l.Exhausted ? "used" : "ok")}" : "")
                + (r.Reset is { Count: > 0 } rs ? $"|reset:{string.Join(",", rs)}" : "")
                + (r.Skipped is { Count: > 0 } sk ? $"|skip:{string.Join(",", sk)}" : ""))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    private static string[] EndSet(CatalogFlowGraph graph)
        => graph.Ends
            .Select(e => $"{e.Id}|{e.Kind}|{e.Reason ?? ""}|{e.Outcome ?? ""}|{e.NextFlow ?? ""}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    [Test]
    public void Refused_delivery_action_then_undo_ends_not_delivered_also_when_undo_fails()
    {
        var spec = Parse("",
            S("ship", """ "call": {"type": "git_action", "key": "push"}, "routes": {"pass": "complete", "denied": {"goto": "undo"}, "failed": "escalate", "blocked": "escalate"} """, "bookkeeping"),
            S("undo", """ "only_on_fail": true, "call": {"type": "git_action", "key": "commit"} """, "bookkeeping"));

        var graph = CatalogFlowPolicy.ExportGraph(spec);
        graph.StartStages.Should().Equal("ship");
        graph.Note.Should().NotBeNullOrWhiteSpace();

        EndSet(graph).Should().BeEquivalentTo(new[]
        {
            "end:complete|complete||completed|",
            "end:escalate:blocked|escalate|blocked||",
            "end:escalate:stage_failed|escalate|stage_failed||",
            "end:not_delivered:approval_declined|not_delivered|approval_declined||",
            "end:not_delivered:undo_failed|not_delivered|undo_failed||",
        });

        RouteSet(graph).Should().BeEquivalentTo(new[]
        {
            "ship->end:complete|pass||engine|flow",
            "ship->end:escalate:stage_failed|failed||engine|flow",
            "ship->end:escalate:blocked|blocked||engine|flow",
            "ship->undo|denied||engine|flow",
            // Implicit needs_approval default ask: approve retries ship, deny refuses delivery -> undo
            "ship->ship|needs_approval|approve|person|def",
            "ship->undo|needs_approval|deny|person|def",
            // Undo stage routes: pass -> not_delivered:approval_declined, failed/blocked/denied/needs_approval/nothing_to_do -> not_delivered:undo_failed
            "undo->end:not_delivered:approval_declined|pass||engine|def",
            "undo->end:not_delivered:undo_failed|failed||engine|def",
            "undo->end:not_delivered:undo_failed|blocked||engine|def",
            "undo->end:not_delivered:undo_failed|denied||engine|def",
            "undo->end:not_delivered:undo_failed|needs_approval||engine|def",
            "undo->end:not_delivered:undo_failed|nothing_to_do||engine|def",
        });
    }

    [Test]
    public void Refused_child_ends_its_parent_as_not_delivered()
    {
        var spec = Parse("",
            S("call_child", """
                "sub_flow": {"workflow_id": "sub-deliver", "version": "1.0.0"},
                "routes": {"completed": "complete", "escalated": "escalate", "halted": "halt", "depth_limit": "halt"}
                """));

        var graph = CatalogFlowPolicy.ExportGraph(spec);

        EndSet(graph).Should().BeEquivalentTo(new[]
        {
            "end:complete|complete||completed|",
            "end:escalate:child_escalated|escalate|child_escalated||",
            "end:halt:cancelled|halt|cancelled||",
            "end:halt:halted_by_flow|halt|halted_by_flow||",
            "end:not_delivered:approval_declined|not_delivered|approval_declined||",
            "end:not_delivered:undo_failed|not_delivered|undo_failed||",
        });

        RouteSet(graph).Should().BeEquivalentTo(new[]
        {
            "call_child->end:complete|completed||engine|flow",
            "call_child->end:escalate:child_escalated|escalated||engine|flow",
            "call_child->end:halt:halted_by_flow|halted||engine|flow",
            "call_child->end:halt:cancelled|child_stopped||engine|flow",
            "call_child->end:not_delivered:approval_declined|child_refused||engine|def",
            "call_child->end:not_delivered:undo_failed|child_refused_undo_failed||engine|def",
            "call_child->end:halt:halted_by_flow|depth_limit||engine|flow",
        });
    }

    [Test]
    public void Child_stopped_by_person_with_orchestrator_ask_halts()
    {
        var spec = Parse(""" "loops": {"again": {"max": 1}} """,
            S("prep", """ "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
            S("child", """
                "sub_flow": {"workflow_id": "sub-work", "version": "1.0.0"},
                "routes": {
                  "completed": "complete",
                  "escalated": "escalate",
                  "halted": {"ask": {"timeout": "none", "answers": "orchestrator", "choices": {"redo": {"goto": "prep", "loop": "again", "else": "escalate"}, "stop": "halt"}}},
                  "depth_limit": "halt"
                }
                """));

        var graph = CatalogFlowPolicy.ExportGraph(spec);

        // When child is stopped by a person and routes.halted is an orchestrator ask,
        // the engine halts immediately with ReasonCancelled rather than asking the orchestrator.
        graph.Routes.Should().Contain(r =>
            r.From == "child" && r.To == "end:halt:cancelled" && r.Result == "child_stopped" && r.Actor == "engine");

        // When child halted without a person stopping it, both person and orchestrator can pick redo (while loop has round left),
        // and only person picks stop or sees the used-up else branch.
        graph.Routes.Should().Contain(r =>
            r.From == "child" && r.To == "prep" && r.Result == "halted" && r.Choice == "redo" && r.Actor == "orchestrator");
        graph.Routes.Should().Contain(r =>
            r.From == "child" && r.To == "prep" && r.Result == "halted" && r.Choice == "redo" && r.Actor == "person");
        graph.Routes.Should().Contain(r =>
            r.From == "child" && r.To == "end:halt:cancelled" && r.Result == "halted" && r.Choice == "stop" && r.Actor == "person");
        graph.Routes.Should().NotContain(r =>
            r.From == "child" && r.Result == "halted" && r.Choice == "stop" && r.Actor == "orchestrator");
    }

    [Test]
    public void Blocked_and_needs_approval_without_routes_use_engine_defaults()
    {
        var spec = Parse("",
            S("work", """ "routes": {"pass": "complete", "failed": "escalate", "denied": "halt"} """));

        var graph = CatalogFlowPolicy.ExportGraph(spec);

        RouteSet(graph).Should().BeEquivalentTo(new[]
        {
            "work->end:complete|pass||engine|flow",
            "work->end:escalate:stage_failed|failed||engine|flow",
            "work->end:halt:halted_by_flow|denied||engine|flow",
            // Default blocked ask (no timeout because timeout_seconds is null): retry / abort by person
            "work->work|blocked|retry|person|def",
            "work->end:escalate:aborted_by_person|blocked|abort|person|def",
            // Default needs_approval ask: approve retries work, deny calls Decline -> routes.denied (halt)
            "work->work|needs_approval|approve|person|def",
            "work->end:halt:halted_by_flow|needs_approval|deny|person|def",
        });
    }

    [Test]
    public void Automatic_retries_run_until_used_up_then_fail()
    {
        var spec = Parse("",
            S("flaky", """ "max_retries": 2, "routes": {"pass": "complete", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """));

        var graph = CatalogFlowPolicy.ExportGraph(spec);

        RouteSet(graph).Should().BeEquivalentTo(new[]
        {
            "flaky->end:complete|pass||engine|flow",
            // First attempts retry on flaky until max_retries is used up, then take routes.failed.
            "flaky->flaky|failed||engine|def|loop:retry:2:ok",
            "flaky->end:escalate:stage_failed|failed||engine|flow|loop:retry:2:used",
            "flaky->end:escalate:blocked|blocked||engine|flow",
            "flaky->end:escalate:blocked|denied||engine|flow",
            "flaky->end:escalate:approval_missing|needs_approval||engine|flow",
        });
    }

    [Test]
    public void Persons_choice_resetting_its_own_loop_has_no_used_up_branch()
    {
        var spec = Parse(""" "loops": {"redo": {"max": 2}}, "outcomes": {"gave_up": "escalate"} """,
            S("draft", """ "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
            Gate("check", """
                "timeout": "none",
                "choices": {"ok": "Ship", "again": "Try again"},
                "routes": {
                  "ok": "complete",
                  "again": {"goto": "draft", "loop": "redo", "reset": ["redo"], "else": {"end": "gave_up"}}
                }
                """));

        var graph = CatalogFlowPolicy.ExportGraph(spec);

        // Because the person's "again" choice resets "redo" before checking HasRoundLeft,
        // "gave_up" is NEVER reachable!
        graph.Ends.Should().NotContain(e => e.Outcome == "gave_up");
        graph.Routes.Should().Contain(r =>
            r.From == "check" && r.To == "draft" && r.Result == "again" && r.Actor == "person"
            && r.Loop != null && r.Loop.Name == "redo" && !r.Loop.Exhausted
            && r.Reset != null && r.Reset.Contains("redo"));
        graph.Routes.Should().NotContain(r => r.From == "check" && r.Loop != null && r.Loop.Exhausted);
    }

    [Test]
    public void Gate_with_choices_and_deadline_explicit_ask_vs_implicit_approval_and_timeout_after_never_started()
    {
        // 1. Gate with choices and a deadline (timeout_seconds: 60)
        var gateSpec = Parse("",
            Gate("decide", """
                "timeout_seconds": 60,
                "choices": {"yes": "Go", "no": "Stop"},
                "routes": {"yes": "complete", "no": "halt", "timed_out": "escalate"}
                """));
        var gateGraph = CatalogFlowPolicy.ExportGraph(gateSpec);
        RouteSet(gateGraph).Should().BeEquivalentTo(new[]
        {
            "decide->end:complete|yes|yes|person|flow",
            "decide->end:halt:cancelled|no|no|person|flow",
            "decide->end:escalate:wait_expired|timed_out|timed_out|timeout|flow",
        });

        // 2. Explicit ask vs implicit pre-stage human_approval_action on a work stage
        var approvalSpec = Parse("",
            S("guarded", """
                "human_approval_action": "deploy.prod",
                "timeout_seconds": 120,
                "routes": {
                  "pass": "complete",
                  "denied": "halt",
                  "timed_out": "escalate",
                  "failed": {"ask": {"timeout": "none", "choices": {"retry": "retry", "quit": "halt"}}},
                  "blocked": "escalate",
                  "needs_approval": "escalate"
                }
                """));
        var approvalGraph = CatalogFlowPolicy.ExportGraph(approvalSpec);
        RouteSet(approvalGraph).Should().BeEquivalentTo(new[]
        {
            // Implicit pre-step approval gate decline & timeout
            "guarded->end:halt:halted_by_flow|denied|decline|person|flow",
            "guarded->end:escalate:wait_expired|timed_out|timed_out|timeout|flow",
            // Step routes after approval
            "guarded->end:complete|pass||engine|flow",
            "guarded->end:halt:halted_by_flow|denied||engine|flow",
            "guarded->end:escalate:blocked|blocked||engine|flow",
            "guarded->end:escalate:approval_missing|needs_approval||engine|flow",
            // Explicit ask choices on failed
            "guarded->guarded|failed|retry|person|flow",
            "guarded->end:halt:cancelled|failed|quit|person|flow",
        });

        // 3. Timeout after a step that never started:
        //    first has an undo (undo_first); second fills from first and has its own undo (undo_second)
        //    plus a failed ask WITH a deadline. When second never starts (not_filled) and its ask times out,
        //    UndoOfEarlierWork skips undo_second (because second never ran) and enters undo_first!
        var neverStartedSpec = Parse("",
            S("first", """
                "output": {"local": {"note": {"max_chars": 100}}},
                "routes": {"pass": "next", "failed": {"goto": "undo_first"}, "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"}
                """),
            S("second", """
                "reads_stages": ["first"],
                "brief": {"fill": "Use {first.note}"},
                "timeout_seconds": 60,
                "routes": {
                  "pass": "complete",
                  "failed": {"ask": {"choices": {"undo": {"goto": "undo_second"}, "abort": "escalate"}}},
                  "blocked": "escalate",
                  "denied": "escalate",
                  "needs_approval": "escalate"
                }
                """),
            S("undo_second", """ "only_on_fail": true """, "bookkeeping"),
            S("undo_first", """ "only_on_fail": true """, "bookkeeping"));

        var nsGraph = CatalogFlowPolicy.ExportGraph(neverStartedSpec);
        // Normal failure of second (step ran) timing out at ask -> undo_second
        nsGraph.Routes.Should().Contain(r =>
            r.From == "second" && r.To == "undo_second" && r.Result == "failed" && r.Choice == "timed_out" && r.Actor == "timeout");
        // Never-started failure of second (not_filled) timing out at ask -> UndoOfEarlierWork skips undo_second -> undo_first!
        nsGraph.Routes.Should().Contain(r =>
            r.From == "second" && r.To == "undo_first" && r.Result == "not_filled" && r.Choice == "timed_out" && r.Actor == "timeout");
    }

    [Test]
    public void Covers_for_each_finally_after_calls_on_fail_local_flow_and_waiting_for_checks()
    {
        // A. for_each + on_fail (unrouted)
        var forEachSpec = Parse("",
            S("list", ""),
            S("each", """ "allowed_tools": ["bash"], "for_each": {"from_stage": "list", "max": 4}, "on_fail": {"goto": "undo_each"} """),
            S("undo_each", """ "allowed_tools": ["bash"], "for_each": {"from_stage": "each"}, "only_on_fail": true """));
        var forEachGraph = CatalogFlowPolicy.ExportGraph(forEachSpec);
        forEachGraph.Stages.Single(s => s.StageId == "each").ForEach.Should().BeEquivalentTo(
            new { FromStage = "list", Max = 4, Mode = "sequential", OnError = "stop" });
        forEachGraph.Routes.Should().Contain(r => r.From == "each" && r.To == "undo_each" && r.Result == "failed");
        // When each fails with no targets changed, PastEmptyUndos skips undo_each straight to escalate:failed_and_undone!
        forEachGraph.Routes.Should().Contain(r => r.From == "each" && r.To == "end:escalate:failed_and_undone" && r.Result == "failed");

        // B. finally + after calls + local_flow.run + forge.pr.checks.wait
        var richSpec = Parse(""" "inputs": {"extra": ["yes", "no"]} """,
            S("pick", """ "output": {"local": {"repo": {"max_chars": 100}}}, "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
            S("prep", """
                "reads_stages": ["pick"],
                "call": {"type": "tracker_action", "key": "local_flow.run", "params": {"flow": "run.worktrees.prepare", "repository": {"fill": "{pick.repo}"}}},
                "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"}
                """, "bookkeeping"),
            S("work", """
                "when": [{"input": "extra", "in": ["yes"]}],
                "after": [{"type": "verify_gate", "checks": ["tests"]}, {"type": "git_action", "key": "commit"}],
                "routes": {"pass": "next", "revise": "escalate", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"}
                """),
            S("wait_ci", """
                "call": {"type": "tracker_action", "key": "forge.pr.checks.wait"},
                "result": ["passed", "checks_failed"],
                "routes": {"passed": "complete", "checks_failed": "escalate", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"}
                """, "bookkeeping"),
            S("tidy", """ "finally": true """));

        var richGraph = CatalogFlowPolicy.ExportGraph(richSpec);
        richGraph.Stages.Single(s => s.StageId == "prep").LocalFlow.Should().Be("run.worktrees.prepare");
        richGraph.Stages.Single(s => s.StageId == "work").When.Should().HaveCount(1);
        richGraph.Stages.Single(s => s.StageId == "work").After.Should().HaveCount(2);
        richGraph.Stages.Single(s => s.StageId == "wait_ci").Call!.Key.Should().Be("forge.pr.checks.wait");
        // When extra=no, prep skips work directly to wait_ci!
        richGraph.Routes.Should().Contain(r =>
            r.From == "prep" && r.To == "wait_ci" && r.Skipped != null && r.Skipped.Contains("work"));
        // All terminal transitions pass through finally stage tidy, which closes to the real ends!
        richGraph.Routes.Should().Contain(r => r.From == "wait_ci" && r.To == "tidy" && r.Result == "passed");
        richGraph.Routes.Should().Contain(r => r.From == "tidy" && r.To == "end:complete" && r.InFinally);
        richGraph.Routes.Should().Contain(r => r.From == "tidy" && r.To == "end:escalate:escalated_by_flow" && r.InFinally);
    }

    [Test]
    public void Fails_loudly_when_state_limit_is_exceeded()
    {
        var spec = Parse(""" "loops": {"a": {"max": 2}, "b": {"max": 2}} """,
            S("s1", """ "routes": {"pass": "next", "failed": {"goto": "s1", "loop": "a", "else": "escalate"}, "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
            S("s2", """ "routes": {"pass": "complete", "failed": {"goto": "s1", "loop": "b", "else": "escalate"}, "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """));

        var act = () => CatalogFlowPolicy.ExportGraph(spec, maxStates: 2);
        act.Should().Throw<InvalidOperationException>().WithMessage("*state limit*");
    }

    [Test]
    public void Random_paths_through_real_engine_match_exported_graph_for_every_made_up_flow()
    {
        var specs = new (string Id, string Version, CatalogFlowSpec Spec)[]
        {
            ("refused-undo", "1.0.0", Parse("",
                S("ship", """ "call": {"type": "git_action", "key": "push"}, "routes": {"pass": "complete", "denied": {"goto": "undo"}, "failed": "escalate", "blocked": "escalate"} """, "bookkeeping"),
                S("undo", """ "only_on_fail": true, "call": {"type": "git_action", "key": "commit"} """, "bookkeeping"))),
            ("child-stop", "1.0.0", Parse(""" "loops": {"again": {"max": 2}} """,
                S("prep", """ "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                S("child", """
                    "sub_flow": {"workflow_id": "sub-work", "version": "1.0.0"},
                    "routes": {
                      "completed": "complete",
                      "escalated": "escalate",
                      "halted": {"ask": {"timeout": "none", "answers": "orchestrator", "choices": {"redo": {"goto": "prep", "loop": "again", "else": "escalate"}, "stop": "halt"}}},
                      "depth_limit": "halt"
                    }
                    """))),
            ("retries-and-defaults", "1.0.0", Parse("",
                S("flaky", """ "max_retries": 2, "routes": {"pass": "complete", "failed": "escalate", "denied": "halt"} """))),
            ("reset-own-loop", "1.0.0", Parse(""" "loops": {"redo": {"max": 2}}, "outcomes": {"gave_up": "escalate"} """,
                S("draft", """ "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                Gate("check", """ "timeout": "none", "choices": {"ok": "Ship", "again": "Again"}, "routes": {"ok": "complete", "again": {"goto": "draft", "loop": "redo", "reset": ["redo"], "else": {"end": "gave_up"}}} """))),
            ("gate-deadline-and-approval", "1.0.0", Parse("",
                S("guarded", """ "human_approval_action": "deploy.prod", "timeout_seconds": 60, "routes": {"pass": "next", "denied": "halt", "timed_out": "escalate", "failed": {"ask": {"choices": {"retry": "retry", "quit": "halt"}}}, "blocked": "escalate", "needs_approval": "escalate"} """),
                Gate("decide", """ "timeout_seconds": 60, "choices": {"yes": "Go", "no": "Stop"}, "routes": {"yes": "complete", "no": "halt", "timed_out": "escalate"} """))),
            ("never-started-timeout", "1.0.0", Parse("",
                S("first", """ "output": {"local": {"note": {"max_chars": 100}}}, "routes": {"pass": "next", "failed": {"goto": "undo_first"}, "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                S("second", """ "reads_stages": ["first"], "brief": {"fill": "Use {first.note}"}, "timeout_seconds": 60, "routes": {"pass": "complete", "failed": {"ask": {"choices": {"undo": {"goto": "undo_second"}, "abort": "escalate"}}}, "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                S("undo_second", """ "only_on_fail": true """, "bookkeeping"),
                S("undo_first", """ "only_on_fail": true """, "bookkeeping"))),
            ("unrouted-for-each", "1.0.0", Parse("",
                S("list", ""),
                S("each", """ "allowed_tools": ["bash"], "for_each": {"from_stage": "list", "max": 4}, "on_fail": {"goto": "undo_each"} """),
                S("undo_each", """ "allowed_tools": ["bash"], "for_each": {"from_stage": "each"}, "only_on_fail": true """))),
            ("finally-when-after-checks", "1.0.0", Parse(""" "inputs": {"extra": ["yes", "no"]} """,
                S("pick", """ "output": {"local": {"repo": {"max_chars": 100}}}, "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                S("prep", """ "reads_stages": ["pick"], "call": {"type": "tracker_action", "key": "local_flow.run", "params": {"flow": "run.worktrees.prepare", "repository": {"fill": "{pick.repo}"}}}, "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """, "bookkeeping"),
                S("work", """ "when": [{"input": "extra", "in": ["yes"]}], "after": [{"type": "verify_gate", "checks": ["tests"]}, {"type": "git_action", "key": "commit"}], "routes": {"pass": "next", "revise": "escalate", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                S("wait_ci", """ "call": {"type": "tracker_action", "key": "forge.pr.checks.wait"}, "result": ["passed", "checks_failed"], "routes": {"passed": "complete", "checks_failed": "escalate", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """, "bookkeeping"),
                S("tidy", """ "finally": true """))),
            ("hashes-and-binds", "1.0.0", Parse(""" "hashes": ["plan"] """,
                S("draft", """ "hash": {"lock": "plan"}, "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """),
                Gate("sign", """ "binds": "plan", "timeout": "none", "routes": {"pass": "next", "denied": "halt"} """),
                S("apply", """ "hash": {"match": "plan"}, "routes": {"pass": "complete", "hash_changed": "escalate", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} """))),
        };

        foreach (var (id, version, spec) in specs)
        {
            var graph = CatalogFlowPolicy.ExportGraph(spec);
            var mismatches = VerifyRandomPaths(id, version, spec, graph, paths: 120, seed: 42);
            mismatches.Should().BeEmpty($"random paths for {id}@{version} must all be covered by ExportGraph");
        }
    }

    private static IEnumerable<string> AvailableFlowFolders()
    {
        var given = Environment.GetEnvironmentVariable(BrainFlowFiles.FolderVariable);
        if (!string.IsNullOrWhiteSpace(given))
            return new[] { "samples", "definitions" };
        try
        {
            return BrainFlowFiles.Folders;
        }
        catch (DirectoryNotFoundException)
        {
            // When dotnet --artifacts-path places binaries outside the repo tree, samples still sit under AppContext.BaseDirectory.
            return new[] { "samples" };
        }
    }

    [TestCaseSource(nameof(AvailableFlowFolders))]
    public void Export_and_random_paths_cover_every_available_flow_version(string folder)
    {
        var failures = new List<string>();
        foreach (var file in BrainFlowFiles.In(folder))
        {
            var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
            if (spec is null) continue; // Coded flowchart (no catalogSpec)

            CatalogFlowGraph graph;
            try
            {
                graph = CatalogFlowPolicy.ExportGraph(spec with { WorkflowId = file.FlowId });
            }
            catch (Exception ex)
            {
                failures.Add($"{file.FlowId}@{file.Version} stage=- mismatch=export_failed({ex.GetType().Name})");
                continue;
            }

            failures.AddRange(VerifyRandomPaths(file.FlowId, file.Version.ToString(), spec, graph, paths: 80, seed: 1337));
        }

        // Public CI logs: only flow id, version, step id, and mismatch kind — never texts or definitions.
        failures.Should().BeEmpty(string.Join("\n", failures.Take(50)));
    }

    /// <summary>
    /// Runs random valid paths through the real <see cref="CatalogFlowPolicy"/> engine and verifies every
    /// step transition and terminal end appears in <paramref name="graph"/>.
    /// Logs ONLY flow id, version, step id, and mismatch kind — never prompts, texts, or definitions.
    /// </summary>
    internal static List<string> VerifyRandomPaths(
        string flowId, string version, CatalogFlowSpec spec, CatalogFlowGraph graph, int paths = 100, int seed = 1337)
    {
        var rng = new Random(seed);
        var specJson = JsonSerializer.Serialize(spec);
        var edges = graph.Routes.Select(r => (r.From, r.To)).ToHashSet();
        var ends = graph.Ends.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var starts = graph.StartStages.ToHashSet(StringComparer.Ordinal);
        var mismatches = new List<string>();

        for (var p = 0; p < paths; p++)
        {
            Dictionary<string, string>? inputs = null;
            if (spec.Inputs is { Count: > 0 } declInputs)
            {
                inputs = declInputs.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.Values[rng.Next(kv.Value.Values.Count)],
                    StringComparer.Ordinal);
            }

            var depth = rng.Next(8) == 0 ? BrainFlowSubflows.MaxDepth : 1;
            var state = CatalogFlowPolicy.Initial(flowId, specJson, maxStepsOverride: 500, depth: depth, inputs: inputs);
            if (!state.IsTerminal && !starts.Contains(state.CurrentStageId))
                mismatches.Add($"{flowId}@{version} stage={state.CurrentStageId} mismatch=missing_start_stage");

            for (var step = 0; step < 60 && !state.IsTerminal; step++)
            {
                var fromStage = state.CurrentStage!;
                var fromId = fromStage.StageId;
                var wasPendingAsk = state.PendingAsk is not null;
                var wasPreApproval = !wasPendingAsk && !fromStage.IsGate && CatalogFlowPolicy.IsAwaitingApproval(state);

                CatalogFlowState next;
                if (CatalogFlowPolicy.IsAwaitingApproval(state))
                {
                    var wait = CatalogFlowPolicy.PendingApprovalOf(state)!;
                    var options = JsonNode.Parse(wait.OptionsJson)!.AsArray()
                        .Select(o => (Id: o!["id"]!.GetValue<string>(), Auto: o["orchestrator"]?.GetValue<bool>() == true))
                        .ToList();
                    var canTimeout = wait.TimeoutSeconds != WaitForHumanResponseActivity.NoTimeout;
                    var canNotShown = wait.Text is not null;

                    var roll = rng.Next(options.Count + (canTimeout ? 1 : 0) + (canNotShown ? 1 : 0));
                    if (canTimeout && roll == options.Count)
                    {
                        next = CatalogFlowPolicy.ApplyHumanResponse(state, timedOut: true, choice: null, DesktopLoopSettle.ByUnknown);
                    }
                    else if (canNotShown && roll >= options.Count)
                    {
                        next = CatalogFlowPolicy.ApplyHumanResponse(state, timedOut: false, CatalogFillReasons.MissingOutput, DesktopLoopSettle.ByPerson);
                    }
                    else
                    {
                        var picked = options[roll];
                        var by = picked.Auto && rng.Next(2) == 0 ? DesktopLoopSettle.ByOrchestrator : DesktopLoopSettle.ByPerson;
                        next = CatalogFlowPolicy.ApplyHumanResponse(state, timedOut: false, picked.Id, by);
                    }
                }
                else
                {
                    var (outcome, receipt) = PickRandomReceipt(state, fromStage, rng);
                    next = CatalogFlowPolicy.Advance(state, outcome, receipt);
                }

                // Step budget exhaustion is a runtime safety cutoff, not a static flow route.
                if (next.IsTerminal && next.ReasonCode == "step_budget_exhausted") break;

                // Pre-stage approval approve stays on the stage to execute its step (no stage transition yet).
                if (wasPreApproval && !next.IsTerminal && next.StageIndex == state.StageIndex && next.PendingAsk is null && next.CurrentStageApproved)
                {
                    state = next;
                    continue;
                }

                // Entering a PendingAsk stays on the stage waiting for an answer; the edge is checked when answered.
                if (!next.IsTerminal && next.PendingAsk is not null)
                {
                    state = next;
                    continue;
                }

                var toId = next.IsTerminal ? CatalogFlowPolicy.GraphEndIdOf(next) : next.CurrentStageId;
                if (next.IsTerminal)
                {
                    var directive = CatalogFlowPolicy.TerminalDirective(next);
                    if (!ends.TryGetValue(toId, out var end))
                        mismatches.Add($"{flowId}@{version} stage={fromId} mismatch=missing_end({toId})");
                    else if (end.Kind != directive.Kind || end.Reason != directive.ReasonCode)
                        mismatches.Add($"{flowId}@{version} stage={fromId} mismatch=end_fields({toId})");
                }

                if (!edges.Contains((fromId, toId)))
                    mismatches.Add($"{flowId}@{version} stage={fromId} mismatch=missing_edge(->{toId})");

                state = next;
            }
        }

        return mismatches.Distinct(StringComparer.Ordinal).ToList();
    }

    private static (string Outcome, string ReceiptJson) PickRandomReceipt(CatalogFlowState state, CatalogStageSpec stage, Random rng)
    {
        if (stage.SubFlow is not null)
        {
            var choices = new List<(string Outcome, StepReceipt Receipt)>();
            var customOutcomes = stage.Routes?.Keys
                .Where(k => !CatalogRouteKeys.IsReserved(k) && k is not ("completed" or "escalated" or "halted"))
                .ToList() ?? new List<string>();
            choices.Add((WaitForDesktopStepActivity.OutcomeSucceeded, new StepReceipt { Status = ReceiptStatus.Succeeded, Result = "completed", Targets = 1 }));
            foreach (var c in customOutcomes)
                choices.Add((WaitForDesktopStepActivity.OutcomeSucceeded, new StepReceipt { Status = ReceiptStatus.Succeeded, Result = c, Targets = 1 }));
            choices.Add((WaitForDesktopStepActivity.OutcomeFailed, new StepReceipt { Status = ReceiptStatus.Failed, Result = "escalated" }));
            choices.Add((WaitForDesktopStepActivity.OutcomeFailed, new StepReceipt { Status = ReceiptStatus.Failed, Result = "halted" }));
            choices.Add((WaitForDesktopStepActivity.OutcomeFailed, new StepReceipt { Status = ReceiptStatus.Failed, Result = "halted", ReasonCode = CatalogFlowPolicy.ReasonCancelled }));
            choices.Add((WaitForDesktopStepActivity.OutcomeFailed, new StepReceipt { Status = ReceiptStatus.Failed, Result = "escalated", ReasonCode = CatalogFlowPolicy.ReasonDeclined }));
            choices.Add((WaitForDesktopStepActivity.OutcomeFailed, new StepReceipt { Status = ReceiptStatus.Failed, Result = "escalated", ReasonCode = CatalogFlowPolicy.ReasonUndoFailed }));
            var pick = choices[rng.Next(choices.Count)];
            return (pick.Outcome, BrainCellWire.Serialize(pick.Receipt));
        }

        BrainRole? role = stage.IsAiStage && BrainCellFlowRegistry.TryParseCanonicalRole(stage.Role, out var r) ? r : null;
        var candidates = new List<(string Outcome, string Receipt)>();

        // 1. Passing receipt(s)
        var results = stage.Result is { Count: > 0 } ? stage.Result : new List<string> { string.Empty };
        foreach (var res in results)
        {
            var passing = BuildPassingReceipt(state, stage, role, res.Length > 0 ? res : null);
            candidates.Add((WaitForDesktopStepActivity.OutcomeSucceeded, passing));
        }

        // 2. Failed
        candidates.Add((WaitForDesktopStepActivity.OutcomeFailed, BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = role })));

        // 3. Blocked / NeedsApproval / Denied
        candidates.Add((WaitForDesktopStepActivity.OutcomeBlocked, BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = role })));
        candidates.Add((WaitForDesktopStepActivity.OutcomeNeedsApproval, BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = role, ActionOutcome = ActionOutcome.NeedsApproval })));
        candidates.Add((WaitForDesktopStepActivity.OutcomeDenied, BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = role, ActionOutcome = ActionOutcome.Denied })));

        // 4. Revise (when applicable)
        if (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint or CatalogProofKinds.ReviewApproved
            || stage.Routes?.ContainsKey(CatalogRouteKeys.Revise) == true || !string.IsNullOrWhiteSpace(stage.OnReviseStage))
        {
            var checks = (stage.Call?.Checks ?? Enumerable.Empty<string>())
                .Concat(stage.After?.SelectMany(c => c.Checks ?? Enumerable.Empty<string>()) ?? Enumerable.Empty<string>())
                .ToHashSet(StringComparer.Ordinal);
            var rev = new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision,
                ExecutedRole = role,
                ReviewApproved = stage.Seats is null && (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved) ? false : null,
                TestsPassed = stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Tests) ? false : null,
                LintPassed = stage.ProofKind is CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Lint) ? false : null,
                Documents = stage.ProofKind == CatalogProofKinds.Document
                    ? new List<DocumentSummary> { new() { Kind = DocumentKind.Summary, Sha256 = HashA, ByteLen = 10, Summary = string.Empty } }
                    : null,
                ActionOutcome = stage.ProofKind == CatalogProofKinds.ActionDone ? ActionOutcome.Done : null,
                Result = stage.Seats is not null ? CatalogFlowPolicy.VoteRejected : null,
                Votes = stage.Seats is not null ? new StepVotes { Approved = 0, Rejected = stage.Seats.Count, Undecided = 0 } : null,
            };
            candidates.Add((WaitForDesktopStepActivity.OutcomeNeedsRevision, BrainCellWire.Serialize(rev)));
        }

        // 5. Hash changed
        if (stage.Hash?.Match is { } matchName)
        {
            var kept = state.Hashes?.GetValueOrDefault(matchName);
            var wrong = kept == HashA ? HashB : HashA;
            candidates.Add((WaitForDesktopStepActivity.OutcomeSucceeded, BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ExecutedRole = role,
                Hashes = new Dictionary<string, string> { [matchName] = wrong },
            })));
        }

        // 6. Not filled (when stage has brief template)
        if (stage.Brief?.Template is not null)
        {
            candidates.Add((WaitForDesktopStepActivity.OutcomeFailed, BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Failed,
                ReasonCode = CatalogFillReasons.MissingOutput,
            })));
        }

        // 7. Partial for_each failure
        if (stage.ForEach is not null && !stage.OnlyOnFail)
        {
            candidates.Add((WaitForDesktopStepActivity.OutcomeFailed, BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Failed,
                ExecutedRole = role,
                Items = new List<StepReceiptItem>
                {
                    new() { Id = "target-0", Status = CatalogTargets.Succeeded },
                    new() { Id = "target-1", Status = CatalogTargets.Failed, ReasonCode = "failed" },
                },
            })));
        }

        return candidates[rng.Next(candidates.Count)];
    }

    private static string BuildPassingReceipt(CatalogFlowState state, CatalogStageSpec stage, BrainRole? role, string? wantedResult)
    {
        var docs = stage.ProofKind == CatalogProofKinds.Document
            ? new List<DocumentSummary> { new() { Kind = DocumentKind.Summary, Sha256 = HashA, ByteLen = 10, Summary = string.Empty } }
            : null;
        Dictionary<string, string>? hashes = null;
        if (stage.Hash is { } hash)
        {
            var val = hash.Match is not null ? state.Hashes?.GetValueOrDefault(hash.Match) ?? HashA : HashA;
            hashes = new Dictionary<string, string> { [hash.Name] = val };
        }
        List<StepReceiptCall>? calls = stage.After is { Count: > 0 } after
            ? Enumerable.Range(0, after.Count).Select(i => new StepReceiptCall { Id = CatalogCalls.IdOf(i), Status = CatalogCalls.Done }).ToList()
            : null;
        List<StepReceiptItem>? items = stage.ForEach is not null
            ? new List<StepReceiptItem> { new() { Id = "target-0", Status = CatalogTargets.Succeeded } }
            : null;
        var checks = (stage.Call?.Checks ?? Enumerable.Empty<string>())
            .Concat(stage.After?.SelectMany(c => c.Checks ?? Enumerable.Empty<string>()) ?? Enumerable.Empty<string>())
            .ToHashSet(StringComparer.Ordinal);
        bool? tests = stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Tests) ? true : null;
        bool? lint = stage.ProofKind is CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Lint) ? true : null;
        bool? review = stage.Seats is null && (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved) ? true : null;
        StepVotes? votes = stage.Seats is not null ? new StepVotes { Approved = stage.Seats.Count, Rejected = 0, Undecided = 0 } : null;
        ActionOutcome? action = stage.Call is not null || stage.ProofKind == CatalogProofKinds.ActionDone || (stage.OnlyOnFail && !string.IsNullOrWhiteSpace(stage.ActionKey))
            ? ActionOutcome.Done
            : null;

        Dictionary<string, JsonElement>? report = null;
        if (stage.Output?.Report is { Count: > 0 } declReport)
        {
            report = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (k, field) in declReport)
            {
                if (field.Enum is { Count: > 0 } vals)
                {
                    var val = k == stage.Output.ResultFrom && wantedResult is not null && vals.Contains(wantedResult, StringComparer.Ordinal)
                        ? wantedResult
                        : vals[0];
                    report[k] = JsonSerializer.SerializeToElement(val);
                }
                else if (field.Count) report[k] = JsonSerializer.SerializeToElement(1);
                else if (field.Bool) report[k] = JsonSerializer.SerializeToElement(true);
                else report[k] = JsonSerializer.SerializeToElement(HashA);
            }
        }

        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ExecutedRole = role,
            Result = stage.Seats is not null ? CatalogFlowPolicy.VoteApproved : (stage.Output?.ResultFrom is null ? wantedResult : null),
            Report = report,
            Documents = docs,
            Hashes = hashes,
            Calls = calls,
            Items = items,
            TestsPassed = tests,
            LintPassed = lint,
            ReviewApproved = review,
            Votes = votes,
            ActionOutcome = action,
            Targets = 1,
        });
    }
}
