using System.Reflection;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using NJsonSchema;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>One rule a definition breaks. <see cref="Detail"/> quotes the definition: keep it out of a cell's logs.</summary>
public sealed record BrainFlowProblem(string Rule, string Detail);

/// <summary>
/// The rules a definition file must pass to run on this cell: the schema, known activities, the
/// safety floors, an honest <c>requires.engine</c>, and that Elsa loads it. The flow tests and the
/// store reader run the same code.
/// </summary>
public static class BrainFlowValidator
{
    public const string Unreadable = "unreadable";
    public const string Schema = "schema";
    public const string UnknownActivity = "unknown_activity";
    public const string LoosenedFloor = "loosened_floor";
    public const string EngineTooLow = "requires_engine_too_low";
    public const string NeedsNewerEngine = "needs_newer_engine";
    public const string EngineMismatch = "requires_engine_mismatch";
    public const string InvalidCatalogSpec = "invalid_catalog_spec";
    public const string InvalidRefusalRoutes = "invalid_refusal_routes";
    public const string InvalidUntilAnswered = "invalid_until_answered";
    public const string InvalidSubFlow = "invalid_sub_flow";
    public const string SubFlowNeedsHigherEngine = "sub_flow_needs_higher_engine";
    public const string NeedsEngineAboveCaller = "needs_engine_above_caller";
    public const string InvalidBlocks = "invalid_blocks";
    /// <summary>A flow in the form <c>blocks.v1</c> that is written for a later engine, or in another version of the form.</summary>
    public const string LaterBlocks = "later_blocks";
    public const string DoesNotLoad = "does_not_load";

    private const string SchemaResource = "brainflow-schema.json";

    private static readonly Lazy<JsonSchema> s_schema = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(SchemaResource)!;
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        return Task.Run(() => JsonSchema.FromJsonAsync(json)).GetAwaiter().GetResult();
    });

    /// <summary>Reads and checks one file. The file is null when it cannot be read at all.</summary>
    /// <param name="published">
    /// It comes from the signed index with its name, version and hash. A flow in the form <c>blocks.v1</c> was checked by the form's rules
    /// when it was published and isn't checked by them again: rules that got stricter since would stop it.
    /// </param>
    public static (BrainFlowFile? File, IReadOnlyList<BrainFlowProblem> Problems) Read(string json, string path, IServiceProvider services, bool published = false)
    {
        // Any error is this file's alone: one bad version must not take the others down.
        try
        {
            var file = BrainFlowCatalog.Parse(json, path);
            return (file, Validate(file, services, published));
        }
        catch (Exception ex)
        {
            return (null, new[] { new BrainFlowProblem(Unreadable, ex.Message) });
        }
    }

    public static IReadOnlyList<BrainFlowProblem> Validate(BrainFlowFile file, IServiceProvider services, bool published = false)
    {
        var problems = s_schema.Value.Validate(file.Json)
            .Select(e => new BrainFlowProblem(Schema, $"{e.Path}: {e.Kind}"))
            .ToList();

        var registry = services.GetRequiredService<IActivityRegistry>();
        var needed = BrainCell.CatalogFlowPolicy.RequiredEngine(file.CatalogSpecJson);
        foreach (var activity in ActivitiesIn(JsonNode.Parse(file.Json)?["root"]))
        {
            var type = activity["type"]!.GetValue<string>();
            if (registry.Find(type) is null)
                problems.Add(new BrainFlowProblem(UnknownActivity, type));
            needed = Math.Max(needed, BrainEngine.Since(type));
            foreach (var (name, value) in activity)
            {
                if (value is not JsonObject input || !input.ContainsKey("expression")) continue;
                needed = Math.Max(needed, BrainEngine.Since(type, name));
            }
            problems.AddRange(FloorProblems(type, activity));
            if (type == BrainEngine.CodingInitTypeName) problems.AddRange(RefusalRouteProblems(file, activity));
            if (type == BrainEngine.RequirementsInitTypeName) problems.AddRange(UntilAnsweredProblems(activity));
            if (type == BrainCell.CatalogFlowActivities.InitTypeName && LiteralSpec(activity) is { } spec)
            {
                needed = Math.Max(needed, BrainCell.CatalogFlowPolicy.RequiredEngine(spec));
                problems.AddRange(BrainCell.CatalogFlowPolicy.ValidateSpec(spec).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
                if (BrainCell.CatalogFlowPolicy.BraceProblem(spec, file.RequiresEngine) is { } brace) problems.Add(new BrainFlowProblem(InvalidCatalogSpec, brace));
                problems.AddRange(BrainCell.CatalogFlowPolicy.OldCallProblems(spec, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
                problems.AddRange(BrainCell.CatalogFlowPolicy.UnknownFieldProblems(spec, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
                problems.AddRange(BrainCell.CatalogFlowPolicy.OrchestratorRepeatProblems(spec, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
            }
        }
        problems.AddRange(HiddenSpecProblems(file).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
        problems.AddRange(BlockProblems(file, published));
        if (file.BlocksJson is not null) needed = Math.Max(needed, BrainEngine.BlocksSince);
        if (needed > file.RequiresEngine)
            problems.Add(new BrainFlowProblem(EngineTooLow, $"uses activities, inputs or spec fields from engine {needed}"));
        if (file.RequiresEngine > BrainEngine.ApiVersion)
            problems.Add(new BrainFlowProblem(NeedsNewerEngine, $"needs engine {file.RequiresEngine}; this is engine {BrainEngine.ApiVersion}"));
        if (file.CatalogSpecJson is not null)
        {
            foreach (var err in BrainCell.CatalogFlowPolicy.ValidateSpec(file.CatalogSpecJson))
                problems.Add(new BrainFlowProblem(InvalidCatalogSpec, err));
            if (BrainCell.CatalogFlowPolicy.BraceProblem(file.CatalogSpecJson, file.RequiresEngine) is { } brace)
                problems.Add(new BrainFlowProblem(InvalidCatalogSpec, brace));
            problems.AddRange(BrainCell.CatalogFlowPolicy.OldCallProblems(file.CatalogSpecJson, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
            problems.AddRange(BrainCell.CatalogFlowPolicy.UnknownFieldProblems(file.CatalogSpecJson, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
            problems.AddRange(BrainCell.CatalogFlowPolicy.OrchestratorRepeatProblems(file.CatalogSpecJson, file.RequiresEngine).Select(e => new BrainFlowProblem(InvalidCatalogSpec, e)));
        }
        if (problems.Count == 0) problems.AddRange(BrainFlowSubflows.ProblemsIn(file));
        // One in blocks isn't given to Elsa.
        if (problems.Count > 0 || file.BlocksJson is not null) return problems;

        try
        {
            var workflow = BrainFlowLoader.Load(file, services);
            if (workflow.Identity.DefinitionId != file.FlowId)
                problems.Add(new BrainFlowProblem(DoesNotLoad, "Elsa reads another definition id"));
        }
        catch (Exception ex)
        {
            problems.Add(new BrainFlowProblem(DoesNotLoad, ex.Message));
        }
        return problems;
    }

    /// <summary>A version in the form <c>blocks.v1</c> is the flow itself and no activity. It has nothing of the other form.</summary>
    private static IEnumerable<BrainFlowProblem> BlockProblems(BrainFlowFile file, bool published)
    {
        BrainFlowProblem No(string detail) => new(InvalidBlocks, detail);
        var types = ActivitiesIn(JsonNode.Parse(file.Json)?["root"]).Select(a => a["type"]!.GetValue<string>()).ToList();
        if (file.BlocksJson is null)
        {
            // The schema allows none, for the form that has none.
            if (types is ["Elsa.Flowchart"]) yield return new BrainFlowProblem(Schema, "#/root.activities: TooFewItems");
            yield break;
        }
        if (types is not ["Elsa.Flowchart"]) yield return No("it has no activity");
        if (file.CatalogSpecJson is not null || file.OnlyForFlows || file.Subflows.Count > 0) yield return No("it has fields of the other form");
        if (file.Pools is not ["desktop"]) yield return No("it is for the desktop pool only");
        if (published) yield break;
        var problems = CheckBlocks(file.BlocksJson, BlocksCheckTime);
        foreach (var problem in problems)
            yield return new BrainFlowProblem(problem.Code is BrainCell.Blocks.BlockRefusals.NotBuiltYet or BrainCell.Blocks.BlockRefusals.OtherFormVersion ? LaterBlocks : InvalidBlocks, $"{problem.Code}: {problem.Where}");
        var flow = BrainCell.Blocks.BlockFlow.Read(file.BlocksJson);
        if (flow is { FormVersion: BrainCell.Blocks.BlockWords.Version } && flow.Id != file.FlowId)
            yield return No(flow.Id is null ? "missing_field: flow: workflow_id" : "the flow has another id than the file");
        // The form has no such rules. They are for the way to the app: how big a message may be, and which title a list of flows can show.
        if (flow is { FormVersion: BrainCell.Blocks.BlockWords.Version } && problems.All(p => p.Code == BrainCell.Blocks.BlockRefusals.NotBuiltYet))
            foreach (var big in BrainCell.Blocks.BlockSizes.TooBig(flow)) yield return No(big);
        if (flow?.Title is not { } title) yield break;
        if (title.EnumerateRunes().Count() > MostTitleCharacters) yield return No($"the title of the flow {file.FlowId} has more than {MostTitleCharacters} characters");
        if (title.EnumerateRunes().Any(System.Text.Rune.IsControl)) yield return No($"the title of the flow {file.FlowId} has a control character");
    }

    /// <summary>Whole characters, however many bytes each has.</summary>
    private const int MostTitleCharacters = 256;

    /// <summary>A good flow takes far less, also a long one on a busy machine.</summary>
    private static readonly TimeSpan BlocksCheckTime = TimeSpan.FromSeconds(60);

    internal static IReadOnlyList<BrainCell.Blocks.BlockProblem> CheckBlocks(string json, TimeSpan time)
    {
        using var stop = new CancellationTokenSource(time);
        try { return BrainCell.Blocks.BlockFlowCheck.Check(BrainCell.Blocks.BlockJson.Read(json), stop.Token); }
        catch (System.Text.Json.JsonException ex) { return [new("no flow file", ex.Message)]; }
        catch (OperationCanceledException) { return [new("no answer", $"the check was not done after {time.TotalSeconds:0} seconds")]; }
    }

    /// <summary>The first engine whose catalog flows may not have a spec the checks cannot see.</summary>
    private const int HiddenSpecRefusedSince = 17;

    /// <summary>
    /// From engine 17 on, a catalog flow runs exactly the spec that was checked: one init activity, with its spec
    /// written out there, or else on the workflow.
    /// </summary>
    private static IEnumerable<string> HiddenSpecProblems(BrainFlowFile file)
    {
        if (file.RequiresEngine < HiddenSpecRefusedSince) yield break;
        var activities = ActivitiesIn(JsonNode.Parse(file.Json)?["root"]).ToList();
        if (file.CatalogSpecJson is null && !activities.Any(a => s_catalogActivities.Contains(a["type"]!.GetValue<string>()))) yield break;

        var inits = activities.Where(a => a["type"]!.GetValue<string>() == BrainCell.CatalogFlowActivities.InitTypeName).ToList();
        if (inits.Count != 1) yield return $"a catalog flow has exactly one {BrainCell.CatalogFlowActivities.InitTypeName} activity, not {inits.Count}";
        foreach (var init in inits)
        {
            // Whatever the case of its name: Elsa may still read it.
            var given = init.Where(p => p.Value is not null && string.Equals(p.Key, "specJson", StringComparison.OrdinalIgnoreCase)).ToList();
            if (given.Any(p => p.Key != "specJson" || !IsWrittenOut(p.Value)))
                yield return $"activity '{init["id"]}': specJson is a literal text, not a variable or an expression; or leave it out and write the spec on the workflow";
            else if (given.Count == 0 && string.IsNullOrWhiteSpace(file.CatalogSpecJson))
                yield return $"activity '{init["id"]}': the flow has no spec";
        }

        static bool IsWrittenOut(JsonNode? input)
            => (input as JsonObject)?["expression"] is JsonObject expression && expression["type"]?.ToString() == "Literal"
               && expression["value"] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);
    }

    /// <summary>
    /// A route the cell could not follow would send the outcome to the person without a word, so the version is refused.
    /// Whatever the case of its name: Elsa may still read it.
    /// </summary>
    private static IEnumerable<BrainFlowProblem> RefusalRouteProblems(BrainFlowFile file, JsonObject activity)
    {
        foreach (var (name, value) in activity.Where(p => p.Value is not null && string.Equals(p.Key, "refusalRoutes", StringComparison.OrdinalIgnoreCase)))
        {
            if (name != "refusalRoutes" || (value as JsonObject)?["expression"] is not JsonObject expression || expression["type"]?.ToString() != "Literal")
                yield return new BrainFlowProblem(InvalidRefusalRoutes, "refusalRoutes is a literal text, not a variable or an expression");
            else
            {
                foreach (var problem in BrainCell.DesktopRefusals.RouteProblems(expression["value"]?.ToString()))
                    yield return new BrainFlowProblem(InvalidRefusalRoutes, problem);
                foreach (var id in BrainCell.DesktopRefusals.FlowsIn(expression["value"]?.ToString()).Where(id => !file.Subflows.ContainsKey(id)))
                    yield return new BrainFlowProblem(InvalidRefusalRoutes, $"requires.flows must list {id}, a target of refusalRoutes");
            }
        }
    }

    /// <summary>The flows a disputed refusal of this version can start.</summary>
    internal static IReadOnlySet<string> RefusalFlowsOf(BrainFlowFile file)
        => ActivitiesIn(JsonNode.Parse(file.Json)?["root"]).Where(a => a["type"]?.ToString() == BrainEngine.CodingInitTypeName)
            .SelectMany(a => BrainCell.DesktopRefusals.FlowsIn((a["refusalRoutes"] as JsonObject)?["expression"]?["value"]?.ToString()))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The cell reads it from the file to know what a client needs, so it is written out. Whatever the case of its name: Elsa may still read it.</summary>
    private static IEnumerable<BrainFlowProblem> UntilAnsweredProblems(JsonObject activity)
        => activity.Where(p => p.Value is not null && string.Equals(p.Key, UntilAnswered, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.Key != UntilAnswered || LiteralBool(p.Value) is null)
            .Select(_ => new BrainFlowProblem(InvalidUntilAnswered, "untilAnswered is a literal true or false, not a variable or an expression"));

    /// <summary>A requirements flow without a limit on question rounds.</summary>
    internal static bool AsksUntilAnswered(BrainFlowFile file)
        => ActivitiesIn(JsonNode.Parse(file.Json)?["root"])
            .Any(a => a["type"]?.ToString() == BrainEngine.RequirementsInitTypeName && LiteralBool(a[UntilAnswered]) == true);

    private const string UntilAnswered = "untilAnswered";

    private static bool? LiteralBool(JsonNode? input)
        => (input as JsonObject)?["expression"] is JsonObject expression && expression["type"]?.ToString() == "Literal"
           && expression["value"] is JsonValue value && value.TryGetValue<bool>(out var given) ? given : null;

    private static readonly IReadOnlySet<string> s_catalogActivities = new HashSet<string>(StringComparer.Ordinal)
    {
        BrainCell.CatalogFlowActivities.InitTypeName, BrainCell.CatalogFlowActivities.PrepareTypeName,
        BrainCell.CatalogFlowActivities.AdvanceTypeName, BrainCell.CatalogFlowActivities.FinishTypeName,
    };

    /// <summary>A catalog spec written on the init activity itself, which overrides the one on the workflow.</summary>
    private static string? LiteralSpec(JsonObject activity)
        => (activity["specJson"] as JsonObject)?["expression"] is JsonObject expression
           && expression["type"]?.ToString() == "Literal"
           && expression["value"]?.ToString() is { } spec && !string.IsNullOrWhiteSpace(spec)
            ? spec
            : null;

    /// <summary>
    /// A policy value outside its safety bounds. The policies clamp these values anyway; refusing the
    /// file shows the mistake instead of hiding it.
    /// </summary>
    private static IEnumerable<BrainFlowProblem> FloorProblems(string type, JsonObject activity)
    {
        foreach (var (name, value) in activity)
        {
            if (value is null || BrainSafetyBounds.For(type, name) is not { } bound) continue;
            var problem = new BrainFlowProblem(LoosenedFloor, $"{type}.{name} must be a literal within [{bound.Min}, {bound.Max}]");
            var expression = (value as JsonObject)?["expression"] as JsonObject;
            if (expression?["type"]?.ToString() != "Literal" || expression["value"] is not JsonValue literal)
            {
                yield return problem;
                continue;
            }
            IReadOnlyList<int?> numbers;
            if (int.TryParse(literal.ToString(), out var single)) numbers = new int?[] { single };
            else if (name.EndsWith("Json", StringComparison.OrdinalIgnoreCase)) numbers = Budgets(literal.ToString());
            else numbers = new int?[] { null };
            if (numbers.Any(n => n is not { } v || v > bound.Max || (v < bound.Min && !(bound.ZeroMeansUnset && v <= 0))))
                yield return problem;
        }
    }

    private static IReadOnlyList<int?> Budgets(string json)
    {
        if (json.Length == 0) return Array.Empty<int?>(); // Blank means the built-in budgets.
        try
        {
            return JsonNode.Parse(json) is JsonObject o
                ? o.Select(kv => kv.Value is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null).ToList()
                : new int?[] { null };
        }
        catch (System.Text.Json.JsonException)
        {
            return new int?[] { null };
        }
    }

    /// <summary>Every activity object in a definition, nested ones included.</summary>
    private static IEnumerable<JsonObject> ActivitiesIn(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            if (o["type"] is JsonValue t && t.TryGetValue<string>(out _) && o.ContainsKey("id")) yield return o;
            foreach (var (_, child) in o)
                foreach (var found in ActivitiesIn(child)) yield return found;
        }
        else if (node is JsonArray a)
        {
            foreach (var child in a)
                foreach (var found in ActivitiesIn(child)) yield return found;
        }
    }
}
