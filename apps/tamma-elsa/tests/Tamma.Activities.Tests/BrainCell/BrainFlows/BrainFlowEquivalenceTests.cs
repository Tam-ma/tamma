using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime.Features;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows.Legacy;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// The file definitions behave exactly like the C# builders they replaced. Each root flow is
/// driven through the real bridge on the real Elsa runtime twice — once on the old builders (kept
/// under <c>Legacy/</c>), once on the definition files — with the same scripted client: the same
/// start requests, receipts and answers. Every directive, the run's events and the caller's
/// active-run view must match, once instance ids, bookmark tokens, timestamps, Elsa's integer
/// definition version and the new <c>flow_version</c> field are normalized away.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainFlowEquivalenceTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private const int MaxInteractions = 60;

    public enum Profile { Succeed, Fail, Mixed, Blocked }

    private static readonly string[] Roots =
    {
        DesktopCyclePolicy.RootWorkflowId,
        DesktopTriagePolicy.WorkflowId,
        DesktopCodingPolicy.WorkflowId,
        DesktopRequirementsPolicy.WorkflowId,
        DesktopDebugPolicy.WorkflowId,
        RepoGitPolicy.GitCommitPushId,
        RepoGitPolicy.RepoHygieneId,
    };

    private static IEnumerable<TestCaseData> Cases()
    {
        foreach (var root in Roots)
        foreach (var protocol in new[] { "v1", "v2", "v3" })
        foreach (var profile in Enum.GetValues<Profile>())
            yield return new TestCaseData(root, protocol, profile, false).SetName($"{root} {protocol} {profile}");
        // Fan-out: the root spawns children; the active-run view carries their directives.
        foreach (var profile in new[] { Profile.Succeed, Profile.Mixed })
            yield return new TestCaseData(DesktopCyclePolicy.RootWorkflowId, "v2", profile, true)
                .SetName($"{DesktopCyclePolicy.RootWorkflowId} v2 {profile} fan-out");
    }

    [TestCaseSource(nameof(Cases))]
    public async Task File_definitions_drive_the_same_conversation_as_the_old_builders(
        string root, string protocol, Profile profile, bool fanOut)
    {
        BrainFlowFiles.RequireShipped();
        var legacy = await RunAsync(legacy: true, root, protocol, profile, fanOut);
        var files = await RunAsync(legacy: false, root, protocol, profile, fanOut);

        if (profile == Profile.Succeed && protocol == "v2")
            legacy.Should().HaveCountGreaterThan(3, "the happy path must get past the start for the comparison to mean anything");
        files.Should().HaveCount(legacy.Count);
        for (var i = 0; i < legacy.Count; i++)
            files[i].Should().Be(legacy[i], $"entry {i} of the {root} {protocol} {profile} conversation differs");
    }

    // ── one scripted conversation ───────────────────────────────────────

    private static async Task<List<string>> RunAsync(bool legacy, string root, string protocol, Profile profile, bool fanOut)
    {
        await using var provider = await BuildAsync(legacy);
        var trace = new List<string>();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string Record(string kind, object? value) => $"{kind} {Normalize(BrainCellWire.Serialize(value), ids)}";

        var start = await Bridge(provider, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-equivalence",
            Caller = Caller(),
            WorkflowId = root,
            Issue = new IssueContext
            {
                Title = "Add CSV export",
                Labels = fanOut ? new() { "fanout:2" } : new(),
            },
            ProtocolVersion = protocol,
            // v3 runs as v3 only with the cell gate on and full_v3 declared; otherwise it is v2.
            Capabilities = protocol == "v3" ? new() { BrainCellCapabilities.FullV3 } : null,
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", RequestId = "msg-1", Origin = RunOrigin.Chat },
        }, default));
        trace.Add(Record("start", Outcome(start)));
        if (!start.Ok) return trace;
        if (protocol == "v3")
        {
            // A v3 case must run full v3, not fall back to v2.
            using var scope = provider.CreateScope();
            var instance = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = start.Value!.ElsaInstanceId });
            instance!.WorkflowState.Properties.Should().ContainKey(ElsaBrainCellBridgeService.PropFullV3)
                .WhoseValue.Should().Be("true");
        }

        var current = start.Value!;
        var instanceId = current.ElsaInstanceId;
        for (var turn = 0; turn < MaxInteractions; turn++)
        {
            BrainCellResult<InternalCellDirectiveResponse> next;
            switch (current.Decision)
            {
                case InternalCellDecision.Execute execute:
                    var stage = execute.Step.StageId;
                    next = await Bridge(provider, b => b.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-equivalence",
                        Caller = Caller(),
                        ElsaInstanceId = current.ElsaInstanceId,
                        BookmarkToken = current.BookmarkToken,
                        StepSeq = (uint)(turn + 1),
                        StageId = stage,
                        Receipt = ReceiptFor(profile, turn, stage),
                    }, default));
                    trace.Add(Record($"next {stage}", Outcome(next)));
                    break;
                case InternalCellDecision.AwaitHuman awaitHuman:
                    var wait = awaitHuman.Wait;
                    var choice = wait.Options.Count == 0 ? null : ChoiceFor(profile, turn, wait.Options);
                    next = await Bridge(provider, b => b.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-equivalence",
                        Caller = Caller(),
                        ElsaInstanceId = current.ElsaInstanceId,
                        BookmarkToken = current.BookmarkToken,
                        WaitId = wait.WaitId,
                        Choice = choice,
                        Answer = choice is null ? "Use the defaults." : null,
                    }, default));
                    trace.Add(Record($"respond {wait.StageId} {choice}", Outcome(next)));
                    break;
                default:
                    next = null!;
                    break;
            }
            if (next is null || !next.Ok) break;
            current = next.Value!;
        }

        var events = await Bridge(provider, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-equivalence", Caller = Caller(), ElsaInstanceId = instanceId,
        }, default));
        trace.Add(Record("events", Outcome(events)));
        var active = await Bridge(provider, b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        trace.Add(Record("active", Outcome(active)));
        return trace;
    }

    private static object Outcome<T>(BrainCellResult<T> r)
        => r.Ok ? r.Value! : new { status = r.StatusCode, error = r.Error, required_engine = r.RequiredEngine };

    private static readonly string[] OutcomeCycle =
        { "staged", "clean", "committed", "pushed", "gaps-found", "proposed", "applied", "secret-staged", "not-requested" };

    private static StepReceipt ReceiptFor(Profile profile, int turn, string stage)
    {
        var ok = profile switch
        {
            Profile.Succeed => true,
            Profile.Mixed => turn % 3 != 1,
            _ => false,
        };
        var status = profile switch
        {
            Profile.Blocked => ReceiptStatus.Blocked,
            _ when ok => ReceiptStatus.Succeeded,
            Profile.Mixed when turn % 2 == 0 => ReceiptStatus.NeedsRevision,
            _ => ReceiptStatus.Failed,
        };
        return new StepReceipt
        {
            Status = status,
            Outcome = profile == Profile.Succeed ? SucceedOutcome(stage) : OutcomeCycle[turn % OutcomeCycle.Length],
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
            TestsPassed = ok,
            LintPassed = ok,
            ReviewApproved = ok,
            Changed = ok,
            ActionOutcome = ok ? ActionOutcome.Done : ActionOutcome.Denied,
            Acceptance = new AcceptanceCounts { Criteria = 2, Met = ok ? 2 : 1, Unmet = ok ? 0 : 1, Untested = 0 },
            Counts = new Dictionary<string, int> { ["secret"] = 0, ["generated"] = ok ? 0 : 1, ["local"] = 1 },
        };
    }

    private static string? SucceedOutcome(string stage) => stage switch
    {
        "stage" => "staged",
        "hygiene-check" => "clean",
        "commit" => "committed",
        "push" => "pushed",
        "propose" => "proposed",
        "apply" => "applied",
        _ => null,
    };

    private static string ChoiceFor(Profile profile, int turn, List<WaitOption> options) => profile switch
    {
        Profile.Succeed => options[0].Id,
        Profile.Mixed => options[turn % options.Count].Id,
        _ => options[^1].Id,
    };

    // ── normalization ───────────────────────────────────────────────────

    private static readonly HashSet<string> DroppedKeys = new(StringComparer.Ordinal)
    {
        "elsa_instance_id", "bookmark_token", "flow_version", "at_ms", "instance_id", "parent_instance_id", "child_instance_id",
    };

    private static readonly Regex Timestamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", RegexOptions.Compiled);
    private static readonly Regex ElsaVersionLabel = new(@"^([a-z][a-z0-9-]*)@\d+$", RegexOptions.Compiled);
    private static readonly Regex Id = new(@"\b[0-9a-fA-F]{15,}\b|(?<=\bwait-)[0-9a-f]{11}\b|\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.Compiled);

    /// <summary>The JSON with ids replaced by their order of first appearance, timestamps blanked and per-instance keys dropped.</summary>
    private static string Normalize(string json, Dictionary<string, string> ids)
    {
        var node = JsonNode.Parse(json);
        return Walk(node, ids)?.ToJsonString() ?? "null";

        static JsonNode? Walk(JsonNode? n, Dictionary<string, string> ids)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var key in o.Select(kv => kv.Key).ToList())
                    {
                        if (DroppedKeys.Contains(key) || key.EndsWith("_at", StringComparison.Ordinal) || key.EndsWith("_at_ms", StringComparison.Ordinal))
                            o.Remove(key);
                        else
                            o[key] = Walk(o[key]?.DeepClone(), ids);
                    }
                    return o;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++) a[i] = Walk(a[i]?.DeepClone(), ids);
                    return a;
                case JsonValue v when v.TryGetValue<string>(out var s):
                    if (Timestamp.IsMatch(s)) return JsonValue.Create("<time>");
                    // Elsa's integer definition version: a content hash on the old builders, the file's
                    // place in its history now. It labels the run; no behaviour depends on it.
                    if (ElsaVersionLabel.IsMatch(s)) return JsonValue.Create(ElsaVersionLabel.Replace(s, "$1@<n>"));
                    return JsonValue.Create(Id.Replace(s, m =>
                    {
                        if (!ids.TryGetValue(m.Value, out var label)) ids[m.Value] = label = $"<id{ids.Count}>";
                        return label;
                    }));
                default:
                    return n;
            }
        }
    }

    // ── harness ─────────────────────────────────────────────────────────

    private static async Task<ServiceProvider> BuildAsync(bool legacy)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime(r => Register(r, legacy));
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9", EnableFullV3 = true,
        });
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private static void Register(WorkflowRuntimeFeature r, bool legacy)
    {
        if (legacy)
        {
            r.AddWorkflow<LegacyDesktopIssueCycleWorkflow>();
            r.AddWorkflow<LegacyDesktopSubtaskWorkflow>();
            r.AddWorkflow<LegacyDesktopTriageWorkflow>();
            r.AddWorkflow<LegacyDesktopCodingWorkflow>();
            r.AddWorkflow<LegacyDesktopRequirementsWorkflow>();
            r.AddWorkflow<LegacyDesktopDebugWorkflow>();
            r.AddWorkflow<LegacyGitCommitPushWorkflow>();
            r.AddWorkflow<LegacyRepoHygieneWorkflow>();
        }
        else
        {
            r.AddWorkflow<DesktopIssueCycleWorkflow>();
            r.AddWorkflow<DesktopSubtaskWorkflow>();
            r.AddWorkflow<DesktopTriageWorkflow>();
            r.AddWorkflow<DesktopCodingWorkflow>();
            r.AddWorkflow<DesktopRequirementsWorkflow>();
            r.AddWorkflow<DesktopDebugWorkflow>();
            r.AddWorkflow<GitCommitPushWorkflow>();
            r.AddWorkflow<RepoHygieneWorkflow>();
        }
    }

    private static InternalCaller Caller()
        => new() { TenantId = Tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static async Task<BrainCellResult<T>> Bridge<T>(IServiceProvider provider, Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }
}
