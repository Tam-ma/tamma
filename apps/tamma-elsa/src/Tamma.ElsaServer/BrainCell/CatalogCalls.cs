using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// One call the client runs without a model: a bookkeeping stage's <c>call</c>, or one of a work stage's
/// <c>after</c>. <see cref="CatalogCalls"/> lists every type, its keys and their params.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogCall
{
    [JsonPropertyName("type")] public required string Type { get; init; }

    /// <summary>Which action. A <c>verify_gate</c> has <see cref="Checks"/> instead.</summary>
    [JsonPropertyName("key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }

    [JsonPropertyName("checks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Checks { get; init; }

    /// <summary>Each value is a literal, <c>{"fill": "…"}</c>, or for a <c>data</c> param <c>{"from": "stage.field"}</c>.</summary>
    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Params { get; init; }

    [JsonIgnore] internal CallKey? Known => Type == CatalogCalls.VerifyGate ? CatalogCalls.Verify : CatalogCalls.Find(Type, Key);

    /// <summary>The shared flow of the client it runs; null for any other call, and for a flow nobody knows.</summary>
    [JsonIgnore]
    internal LocalFlow? RunsLocalFlow => Known?.Flows is { } flows && Params?.TryGetValue(CatalogCalls.LocalFlow, out var id) == true && id.ValueKind == JsonValueKind.String
        ? flows.FirstOrDefault(f => f.Id == id.GetString()) : null;

    /// <summary>A key nobody knows counts as one that changes something.</summary>
    [JsonIgnore] public bool Changes => Known?.Changes ?? true;

    /// <summary>Takes the work out of the computer or into the main branch; a person's "no" to it ends the run as not delivered.</summary>
    [JsonIgnore] public bool Delivers => Known?.Delivers ?? false;
}

/// <summary>How one call of <c>after</c> ended. Closed values only.</summary>
public sealed class StepReceiptCall
{
    /// <summary><c>call-0</c> for the first call of <c>after</c>, and so on.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary><c>done</c>, <c>needs_approval</c>, <c>denied</c>, <c>failed</c>, <c>skipped</c> or <c>unknown</c>. Only <c>done</c> counts as done.</summary>
    [JsonPropertyName("status")] public required string Status { get; init; }
}

/// <param name="Type"><c>text</c>, <c>bool</c>, <c>text_list</c>, <c>id</c> (a text or a whole number), <c>whole_number</c> or <c>data</c>: a list in the reply of an earlier stage, which only the client has.</param>
/// <param name="Fill">Whether <c>{"fill": "…"}</c> may stand for the value, or for an entry of the list.</param>
/// <param name="Values">The only values there are, also after filling.</param>
/// <param name="MaxChars">Free text of 1 to this many characters, before and after filling. Without it a <c>text</c> is a branch name (<see cref="CatalogCalls.IsRef"/>).</param>
/// <param name="Item">Of a <c>data</c> param: the fields of one entry of the list. The client checks them.</param>
/// <param name="Min">Of a <c>whole_number</c>: the smallest one.</param>
/// <param name="FillOnly">Only <c>{"fill": "{stage.field}"}</c>, with nothing around it: the value is what an earlier stage handed back, never one from the spec.</param>
/// <param name="FromTarget">Left out, the value is the field of that name of the target the run was started for, which only the client has.</param>
internal sealed record CallParam(string Type, bool Fill = false, IReadOnlyList<string>? Values = null, bool Required = false, int? MaxChars = null,
    IReadOnlyDictionary<string, ItemField>? Item = null, int Min = 1, bool FillOnly = false, bool FromTarget = false);

/// <param name="Type"><c>text</c>, <c>text_list</c>, <c>number</c>, <c>id</c> (a text or a whole number), <c>id_list</c>, or <c>list</c> with <paramref name="Item"/>.</param>
/// <param name="Pattern">The regular expression the whole text matches.</param>
internal sealed record ItemField(string Type, bool Required = false, int? MaxChars = null, IReadOnlyList<string>? Values = null,
    IReadOnlyDictionary<string, ItemField>? Item = null, string? Pattern = null);

/// <param name="Changes">Running it twice could do something twice.</param>
/// <param name="SinceEngine">The engine that introduced the key, when it came after its type.</param>
/// <param name="Results">What the call can find: the stage declares exactly these as its <c>result</c>. One with a param only counts when the call has it.</param>
/// <param name="Capability">What a client declares when it makes this call, next to <c>calls_and_fill</c> and <c>data_calls</c>. Null for a call from before engine 21.</param>
/// <param name="MovedTo">The type the key has from <see cref="CatalogCalls.MovedInEngine"/> on. A version that declares an older engine keeps this one.</param>
/// <param name="Flows">The shared flows of the client that the call can run. Each has params of its own, next to <see cref="CatalogCalls.LocalFlow"/>.</param>
internal sealed record CallKey(string Key, bool Changes = true, bool Delivers = false, IReadOnlyDictionary<string, CallParam>? Params = null, int? SinceEngine = null,
    IReadOnlyList<CallResult>? Results = null, IReadOnlyList<LocalFlow>? Flows = null, string? Capability = null, string? MovedTo = null);

/// <summary>A small flow that lives in the client. The cell knows what it takes and hands back, never how it works.</summary>
/// <param name="Capability">What a client declares when it has this flow. Each flow has its own, so a new one never reaches a client without it.</param>
/// <param name="Params">None is called <see cref="CatalogCalls.LocalFlow"/>.</param>
/// <param name="Result">The fields it hands back. They stay on the computer; <c>output.local</c> of the stage names the ones a later stage may read.</param>
internal sealed record LocalFlow(string Id, int SinceEngine, string Capability, IReadOnlyDictionary<string, CallParam> Params, IReadOnlyDictionary<string, ItemField> Result);

/// <param name="NeedsParam">The param without which it cannot happen.</param>
internal sealed record CallResult(string Result, string? NeedsParam = null);

/// <summary>
/// The calls a flow file may name: what the coded flows send today, and nothing else. Exported in the
/// activity catalog, so the flow checker of another repository reads the same list.
/// </summary>
public static partial class CatalogCalls
{
    public const int MaxAfter = 4;
    public const int MaxListValues = 16;
    public const int MaxIssueTitle = 200;
    public const int MaxItemBody = 20_000;
    public const int MaxDataItems = 50;

    /// <summary>The type of a param that names a list in the reply of an earlier stage.</summary>
    public const string Data = "data";

    /// <summary>Files an issue for work the flow defers, so that it is not lost.</summary>
    public const string FileIssue = "file_issue";

    /// <summary>Makes the tag at the commit and publishes the release on the code host.</summary>
    public const string ReleasePublish = "git.release.publish";

    public const int MaxTag = 200;

    /// <summary>Merges the run's own pull request on the code host, at the head that was checked.</summary>
    public const string PrMerge = "merge_pull_request";

    /// <summary>Waits for the checks of a pull request, however long they take.</summary>
    public const string PrChecksWait = "forge.pr.checks.wait";

    /// <summary>Takes down a preview environment. The client refuses one that Tamma did not create.</summary>
    public const string PreviewTeardown = "preview.teardown";

    /// <summary>Runs a shared flow of the client, without a model.</summary>
    public const string LocalFlowRun = "local_flow.run";

    /// <summary>The param that says which one.</summary>
    public const string LocalFlow = "flow";

    /// <summary>
    /// Makes the checkout of one repository, which the later steps of the run then work in. Asked again for the
    /// same repository, the client gives the one that is there.
    /// </summary>
    public const string PrepareWorktrees = "run.worktrees.prepare";

    public const string BranchDeleteLocal = "git.branch.delete.local";
    public const string PrComment = "forge.pr.comment";
    public const string PrReviewComment = "forge.pr.review.comment";

    public const int MaxId = 100;
    internal const string DeadlineMinutes = "deadline_minutes";

    /// <summary>A full commit id.</summary>
    public const string CommitPattern = "^[0-9a-f]{40}$";

    public const string GitAction = "git_action";
    public const string TrackerAction = "tracker_action";

    /// <summary>An action on the code host.</summary>
    public const string ForgeAction = "forge_action";
    public const string HygieneAction = "hygiene_action";
    public const string ProjectProbe = "project_probe";
    public const string VerifyGate = "verify_gate";

    public const string Done = "done";
    public const string NeedsApproval = "needs_approval";
    public const string Denied = "denied";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string Unknown = "unknown";
    public static readonly IReadOnlyList<string> Statuses = new[] { Done, NeedsApproval, Denied, Failed, Skipped, Unknown };

    public const string Tests = "tests";
    public const string Lint = "lint";
    public const string Build = "build";
    public static readonly IReadOnlyList<string> Checks = new[] { Tests, Lint, Build };

    internal static readonly CallKey Verify = new(VerifyGate, Changes: false);

    /// <summary>A flow added later needs an engine and a client capability of its own: <c>local_flows</c> is for the first one.</summary>
    private static readonly IReadOnlyList<LocalFlow> s_localFlows = new LocalFlow[]
    {
        new(PrepareWorktrees, BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecLocalFlowRun], BrainCellCapabilities.LocalFlows,
            new Dictionary<string, CallParam>(StringComparer.Ordinal)
            {
                ["repository"] = new("text", Fill: true, MaxChars: MaxId, FillOnly: true, FromTarget: true),
            },
            Fields(("repository", new("text", true)), ("checkout_id", new("text", true)), ("branch", new("text", true)))),
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<CallKey>> s_keys = new Dictionary<string, IReadOnlyList<CallKey>>(StringComparer.Ordinal)
    {
        [GitAction] = new CallKey[]
        {
            new("commit"),
            new("push", Delivers: true),
            new("open_pull_request", Delivers: true, Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
            {
                // Never filled: the branch to merge into must not come from what a model wrote.
                ["base_ref"] = new("text"), ["allow_detached"] = new("bool"),
            }),
            new("merge", Delivers: true),
            new(PrMerge, Delivers: true, SinceEngine: BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecPrMerge]),
            new(RepoGitPolicy.Stage),
            new(RepoGitPolicy.HygieneCheck, Changes: false),
            new(RepoGitPolicy.Propose, Changes: false),
            new(RepoGitPolicy.Apply),
            new($"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}"),
            new($"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}", Delivers: true),
            OnItems(BranchDeleteLocal, BranchItem) with
            {
                SinceEngine = BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecBranchDeleteLocal], Capability = BrainCellCapabilities.GitBranchDeleteLocal,
            },
        },
        [ForgeAction] = new CallKey[]
        {
            OnItems(PrComment, PrCommentItem) with { SinceEngine = ForgeActionEngine, Capability = BrainCellCapabilities.ForgePrComment },
            OnItems(PrReviewComment, PrReviewItem) with { SinceEngine = ForgeActionEngine, Capability = BrainCellCapabilities.ForgePrReviewComment },
        },
        [TrackerAction] = new CallKey[]
        {
            new(DesktopTriagePolicy.Mark),
            new(DesktopTriagePolicy.WriteLabels, Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
            {
                ["labels"] = new("text_list", Fill: true, Values: TriageLabels.AllowedFinalLabels.Order(StringComparer.Ordinal).ToList(), Required: true),
            }),
            new(DesktopTriagePolicy.CreateChildren),
            new(DesktopTriagePolicy.Unmark),
            new(FileIssue, SinceEngine: BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecFileIssue],
                Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
                {
                    ["title"] = new("text", Fill: true, Required: true, MaxChars: MaxIssueTitle),
                    ["body"] = new("text", Fill: true, Required: true, MaxChars: CatalogFlowPolicy.MaxTemplate),
                    // What a coded flow puts on a deferred finding. No automation label: triage still decides about the issue.
                    ["labels"] = new("text_list", Fill: true, Values: new[] { DesktopFileIssue.KnownIssueLabel, DesktopFileIssue.TechDebtLabel }
                        .Concat(Enum.GetValues<TriagePriority>().Select(TriageLabels.ForPriority)).Order(StringComparer.Ordinal).ToList()),
                }),
            OnItems("tracker.issue.create", ("ref", new("id")), ("title", new("text", true, MaxIssueTitle)), ("body", Body), ("labels", new("text_list")),
                ("assignees", new("text_list")), ("parent", new("id")), ("blocked_by", new("id_list"))),
            OnItems("tracker.issue.comment", ("issue", new("id", true)), ("body", Body)),
            OnItems("tracker.issue.label", ("issue", new("id", true)), ("add", new("text_list")), ("remove", new("text_list"))),
            OnItems("tracker.doc.publish", ("title", new("text", true, MaxIssueTitle)), ("file", new("text", true))),
            OnItems(PrComment, PrCommentItem) with { MovedTo = ForgeAction },
            OnItems(PrReviewComment, PrReviewItem) with { MovedTo = ForgeAction },
            OnItems(BranchDeleteLocal, BranchItem) with { MovedTo = GitAction },
            // The exact commit is named, so a release never follows a branch that moved after the approval.
            OnItems(ReleasePublish, ("tag", new("text", true, MaxTag)), ("commit", new("text", true, Pattern: CommitPattern)), ("title", new("text", MaxChars: MaxIssueTitle)),
                ("notes", new("text", MaxChars: MaxItemBody))) with { SinceEngine = ReleasePublishEngine },
            // Not "failed": that route is for a wait that could not be done.
            new(PrChecksWait, Changes: false, SinceEngine: BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecPrChecksWait],
                Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
                {
                    ["pr"] = new("id", Fill: true, MaxChars: MaxId), [DeadlineMinutes] = new("whole_number"),
                },
                Results: new CallResult[] { new("passed"), new("checks_failed"), new("still_running", DeadlineMinutes) }),
            new(PreviewTeardown, SinceEngine: BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecPreviewTeardown],
                Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
                {
                    ["environment_id"] = new("text", Fill: true, Required: true, MaxChars: MaxId, FillOnly: true),
                }),
            new(LocalFlowRun, Changes: false, SinceEngine: BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecLocalFlowRun],
                Params: new Dictionary<string, CallParam>(StringComparer.Ordinal)
                {
                    [LocalFlow] = new("text", Required: true, Values: s_localFlows.Select(f => f.Id).ToList()),
                },
                Flows: s_localFlows),
            new("worktree.create", SinceEngine: DataCallsEngine),
            new("worktree.remove.clean", SinceEngine: DataCallsEngine),
        },
        [HygieneAction] = Enum.GetValues<HygieneOp>().Select(o => new CallKey(Wire(o), Changes: o == HygieneOp.Apply)).ToList(),
        [ProjectProbe] = Enum.GetValues<ProjectProbeKind>().Select(p => new CallKey(Wire(p), Changes: false)).ToList(),
    };

    private static int DataCallsEngine => BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecDataCalls];

    private static int ReleasePublishEngine => BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecReleasePublish];

    private static int ForgeActionEngine => BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecForgeAction];

    /// <summary>The first engine whose versions may not have the old type of a key with <see cref="CallKey.MovedTo"/>.</summary>
    internal static int MovedInEngine => ForgeActionEngine;

    private static (string, ItemField)[] BranchItem => new (string, ItemField)[] { ("branch", new("text", true)) };

    private static (string, ItemField)[] PrCommentItem => new (string, ItemField)[] { ("pr", new("id")), ("body", Body), ("reply_to", new("id")) };

    private static (string, ItemField)[] PrReviewItem => new (string, ItemField)[]
    {
        ("pr", new("id")), ("verdict", new("text", true, Values: new[] { "approve", "request_changes", "comment" })), ("body", Body),
        ("comments", new("list", Item: Fields(("path", new("text", true)), ("line", new("number", true)), ("body", Body)))),
    };

    private static ItemField Body => new("text", true, MaxItemBody);

    /// <summary>A call for each entry of the one list it names.</summary>
    private static CallKey OnItems(string key, params (string Name, ItemField Field)[] item) => new(key, SinceEngine: DataCallsEngine,
        Params: new Dictionary<string, CallParam>(StringComparer.Ordinal) { ["items"] = new(Data, Required: true, Item: Fields(item)) });

    private static IReadOnlyDictionary<string, ItemField> Fields(params (string Name, ItemField Field)[] fields)
        => fields.ToDictionary(f => f.Name, f => f.Field, StringComparer.Ordinal);

    public static bool IsType(string? type) => type == VerifyGate || (type is not null && s_keys.ContainsKey(type));

    /// <summary>The keys of a type that has them.</summary>
    public static IEnumerable<string> KeysOf(string type) => s_keys[type].Select(k => k.Key);

    /// <summary>Every (type, key) entry registered in the activity catalog.</summary>
    public static IEnumerable<(string Type, string Key)> AllKeys()
        => s_keys.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .SelectMany(kv => kv.Value.Select(k => (kv.Key, k.Key)));

    /// <summary>Every shared client local-flow id registered for <see cref="LocalFlowRun"/>.</summary>
    public static IEnumerable<string> AllLocalFlowIds()
        => s_localFlows.Select(f => f.Id);

    internal static CallKey? Find(string? type, string? key)
        => type is not null && key is not null && s_keys.TryGetValue(type, out var keys) ? keys.FirstOrDefault(k => k.Key == key) : null;

    private static string Wire<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    /// <summary>A branch or remote branch name, written so that no git command can read it as an option.</summary>
    internal static bool IsRef(string? value) => value is not null && RefPattern().IsMatch(value) && !value.Contains("..", StringComparison.Ordinal);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();

    /// <summary>The call as the client gets it. Params that have a field of their own on the wire keep it.</summary>
    public static ExactCall ToWire(CatalogCall call, string stageId) => call.Type switch
    {
        VerifyGate => new ExactCall.VerifyGate(stageId, call.Checks!),
        GitAction => new ExactCall.GitAction(call.Key!,
            call.Params?.TryGetValue("base_ref", out var baseRef) == true ? baseRef.GetString() : null,
            call.Params?.TryGetValue("allow_detached", out var detached) == true ? detached.GetBoolean() : null,
            call.Params?.Where(p => p.Key is not ("base_ref" or "allow_detached")).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) is { Count: > 0 } rest ? rest : null),
        ForgeAction => new ExactCall.ForgeAction(call.Key!, call.Params),
        TrackerAction => new ExactCall.TrackerAction(call.Key!, call.Params),
        HygieneAction => new ExactCall.HygieneAction(Enum.GetValues<HygieneOp>().Single(o => Wire(o) == call.Key)),
        ProjectProbe => new ExactCall.ProjectProbe(new[] { Enum.GetValues<ProjectProbeKind>().Single(p => Wire(p) == call.Key) }),
        _ => throw new InvalidOperationException("unknown call type"),
    };

    /// <summary>One status for each call of <c>after</c>, each once.</summary>
    public static bool AreValid(IReadOnlyList<StepReceiptCall> calls, int count)
        => calls.Count == count && AreWellFormed(calls);

    internal static bool AreWellFormed(IReadOnlyList<StepReceiptCall> calls)
        => calls.Count <= MaxAfter && calls.All(c => c is not null && Statuses.Contains(c.Status, StringComparer.Ordinal))
           && calls.Select(c => c.Id).ToHashSet(StringComparer.Ordinal).SetEquals(Enumerable.Range(0, calls.Count).Select(IdOf));

    public static string IdOf(int index) => $"call-{index}";

    /// <summary>The closed list as data for the activity catalog.</summary>
    internal static JsonArray Describe(int sinceEngine)
    {
        var types = new JsonArray();
        foreach (var (type, keys) in s_keys.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            types.Add(new JsonObject
            {
                ["type"] = type, ["since_engine"] = keys.Min(k => k.SinceEngine ?? sinceEngine),
                ["keys"] = new JsonArray(keys.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (JsonNode)DescribeKey(k)).ToArray()),
            });
        }
        types.Add(new JsonObject
        {
            ["type"] = VerifyGate, ["since_engine"] = sinceEngine,
            ["checks"] = new JsonArray(Checks.Select(c => (JsonNode)c).ToArray()),
        });
        return types;

        static JsonObject DescribeKey(CallKey k)
        {
            var key = new JsonObject { ["key"] = k.Key };
            if (k.SinceEngine is { } since) key["since_engine"] = since;
            if (k.MovedTo is { } moved) key["moved_to"] = new JsonObject { ["type"] = moved, ["engine"] = MovedInEngine };
            if (k.Capability is { } capability) key["capability"] = capability;
            key["changes_something"] = k.Changes;
            key["delivers"] = k.Delivers;
            key["params"] = new JsonObject((k.Params ?? new Dictionary<string, CallParam>()).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)DescribeParam(p.Value))));
            if (k.Results is { } results)
            {
                key["results"] = new JsonArray(results.Select(r => (JsonNode)(r.NeedsParam is { } needs
                    ? new JsonObject { ["result"] = r.Result, ["needs_param"] = needs } : new JsonObject { ["result"] = r.Result })).ToArray());
            }
            if (k.Flows is { } flows)
            {
                key["flows"] = new JsonArray(flows.Select(f => (JsonNode)new JsonObject
                {
                    ["flow"] = f.Id, ["since_engine"] = f.SinceEngine, ["capability"] = f.Capability,
                    ["params"] = new JsonObject(f.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)DescribeParam(p.Value)))),
                    ["result"] = DescribeFields(f.Result),
                }).ToArray());
            }
            return key;
        }

        static JsonObject DescribeParam(CallParam p)
        {
            var param = new JsonObject { ["type"] = p.Type, ["required"] = p.Required, ["fill"] = p.Fill };
            if (p.FillOnly) param["fill_only"] = true;
            if (p.FromTarget) param["from_target"] = true;
            if (p.Type == "whole_number") param["min"] = p.Min;
            if (p.MaxChars is { } max) param["max_chars"] = max;
            if (p.Values is { } values) param["values"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray());
            if (p.Item is { } item)
            {
                param["min_items"] = 1;
                param["max_items"] = MaxDataItems;
                param["item"] = DescribeFields(item);
            }
            return param;
        }

        static JsonObject DescribeFields(IReadOnlyDictionary<string, ItemField> fields)
            => new(fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => KeyValuePair.Create(f.Key, (JsonNode?)DescribeField(f.Value))));

        static JsonObject DescribeField(ItemField f)
        {
            var field = new JsonObject { ["type"] = f.Type, ["required"] = f.Required };
            if (f.MaxChars is { } max) field["max_chars"] = max;
            if (f.Pattern is { } pattern) field["pattern"] = pattern;
            if (f.Values is { } values) field["values"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray());
            if (f.Item is { } item) field["item"] = DescribeFields(item);
            return field;
        }
    }
}
