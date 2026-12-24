using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// What must hold across flows before the cell runs one that starts others (<c>sub_flow</c>): every
/// child is here at its pinned version, takes the inputs it is given, ends in ways the caller handles,
/// and the tree has no cycle and at most <see cref="MaxDepth"/> levels. No run
/// starts a flow that needs a higher engine than its caller declares.
/// </summary>
public static class BrainFlowSubflows
{
    /// <summary>A run a client started, its child, and the child's child.</summary>
    public const int MaxDepth = 3;

    public sealed record RefusedFlow(BrainFlowFile File, IReadOnlyList<BrainFlowProblem> Problems);

    /// <summary>The versions and engines of a problem that is about an engine; null for any other, whose detail can quote a definition.</summary>
    public static string? ShownDetailOf(BrainFlowProblem problem)
        => problem.Rule is BrainFlowValidator.SubFlowNeedsHigherEngine or BrainFlowValidator.NeedsEngineAboveCaller ? problem.Detail : null;

    /// <summary>What a flow that may be called says about itself (<see cref="BrainFlowKeys.Subflow"/>): its inputs, and which are required.</summary>
    /// <param name="GivesData">It has an output besides the codes that say how it ended.</param>
    private sealed record Contract(IReadOnlyDictionary<string, bool> Inputs, bool GivesData);

    /// <summary>
    /// The exact version of <paramref name="childId"/> a caller runs: the version its <c>sub_flow</c>
    /// names, or the one the index pins for its range. Null when there is none, never "the newest".
    /// Also null when the file has no <c>sub_flow</c> for that child.
    /// </summary>
    public static FlowSemVer? PinOf(BrainFlowFile file, string childId) => PinOf(file, CatalogFlowPolicy.EffectiveSpecOf(file), childId);

    /// <param name="spec">The file's spec, already read.</param>
    internal static FlowSemVer? PinOf(BrainFlowFile file, CatalogFlowSpec? spec, string childId)
        => SubFlowsOf(spec).FirstOrDefault(s => s.WorkflowId == childId) is { } sub ? PinOf(file, sub) : null;

    private static FlowSemVer? PinOf(BrainFlowFile file, CatalogSubFlow sub)
    {
        if (!FlowVersionRange.TryParse(sub.Version, out var range)) return null;
        if (file.Calls.TryGetValue(sub.WorkflowId, out var pin)) return range.Matches(pin) ? pin : null;
        return range.Operator == '=' ? range.Floor : null;
    }

    /// <summary>
    /// The flows a version may offer at its end (<c>next_flow</c>), each with its one pinned version. One
    /// without a pin is left out, and <see cref="Check"/> refuses it.
    /// </summary>
    public static IReadOnlyDictionary<string, FlowSemVer> NextFlowsOf(BrainFlowFile file)
        => CatalogFlowPolicy.NextFlowsOf(CatalogFlowPolicy.EffectiveSpecOf(file))
            .Select(id => (Id: id, Pin: NextPinOf(file, id))).Where(n => n.Pin is not null)
            .ToDictionary(n => n.Id, n => n.Pin!.Value, StringComparer.Ordinal);

    private static FlowSemVer? NextPinOf(BrainFlowFile file, string id)
        => file.Subflows.TryGetValue(id, out var range) ? PinOf(file, new CatalogSubFlow { WorkflowId = id, Version = range.ToString()! }) : null;

    /// <summary>True for a flow in <c>requires.flows</c> that this one only offers at its end and never starts.</summary>
    public static bool IsOnlyOffered(BrainFlowFile file, string id) => IsOnlyOffered(file, CatalogFlowPolicy.EffectiveSpecOf(file), id);

    /// <param name="spec">The file's spec, already read.</param>
    internal static bool IsOnlyOffered(BrainFlowFile file, CatalogFlowSpec? spec, string id)
        => file.Subflows.ContainsKey(id) && spec is not null && SubFlowsOf(spec).All(s => s.WorkflowId != id)
           && CatalogFlowPolicy.NextFlowsOf(spec).Contains(id, StringComparer.Ordinal);

    private static IEnumerable<CatalogSubFlow> SubFlowsOf(CatalogFlowSpec? spec)
        => spec?.Stages.Select(s => s.SubFlow).OfType<CatalogSubFlow>() ?? Enumerable.Empty<CatalogSubFlow>();

    /// <summary>
    /// Splits a set into the versions that can run and the ones that cannot. The cell picks the rules of a run by the engine its
    /// version declares, so below a flow it starts a caller loses that flow's newer results without a word. A caller that pins such
    /// a version is refused. When it takes it by its range, the version is left out instead, and the caller gets the one before:
    /// a new version of one flow never takes another away.
    /// </summary>
    /// <param name="pool">The cell's pool; null checks for each pool a version is for.</param>
    public static (IReadOnlyList<BrainFlowFile> Usable, IReadOnlyList<RefusedFlow> Refused) Check(
        IReadOnlyList<BrainFlowFile> files, CellPool? pool = null)
    {
        var byKey = files.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var specs = files.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var pools = pool is { } own ? new[] { own } : Enum.GetValues<CellPool>();
        var usable = files.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var refused = new Dictionary<string, RefusedFlow>(StringComparer.Ordinal);

        // What a run cannot start never counts for the engines, so that is settled first.
        Refuse(files.Select(f => new RefusedFlow(f, StartProblems(f.Key, specs[f.Key]).Concat(Problems(f, new[] { f.FlowId })).Distinct()
            .Select(detail => new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, detail)).ToList())));
        while (Refuse(PinnedTooHigh()) || Refuse(TakenTooHigh())) { }
        return (files.Where(f => usable.ContainsKey(f.Key)).ToList(), files.Where(f => refused.ContainsKey(f.Key)).Select(f => refused[f.Key]).ToList());

        bool Refuse(IEnumerable<RefusedFlow> found)
        {
            var more = found.Where(r => r.Problems.Count > 0).ToList();
            foreach (var r in more)
            {
                refused[r.File.Key] = r;
                usable.Remove(r.File.Key);
            }
            return more.Count > 0;
        }

        // The version of a sub_flow or a next_flow is fixed; null for a flow a run takes by its range.
        (bool Starts, FlowSemVer? Version)? Fixed(BrainFlowFile file, string id)
            => SubFlowsOf(specs[file.Key]).Any(s => s.WorkflowId == id) ? (true, PinOf(file, specs[file.Key], id))
                : IsOnlyOffered(file, specs[file.Key], id) ? (false, NextPinOf(file, id)) : null;

        // The callers whose own pin is too high, and the ones that start a version that is refused.
        IEnumerable<RefusedFlow> PinnedTooHigh() => usable.Values.Select(file => new RefusedFlow(file, file.Subflows.Keys.SelectMany(id =>
        {
            if (Fixed(file, id) is not { Version: { } pin } named) return Enumerable.Empty<BrainFlowProblem>();
            var key = $"{id}@{pin}";
            if (!usable.TryGetValue(key, out var child)) return named.Starts && refused.TryGetValue(key, out var gone) ? gone.Problems : Enumerable.Empty<BrainFlowProblem>();
            return child.RequiresEngine <= file.RequiresEngine ? Enumerable.Empty<BrainFlowProblem>() : new[]
            {
                new BrainFlowProblem(BrainFlowValidator.SubFlowNeedsHigherEngine,
                    $"{file.Key} declares engine {file.RequiresEngine}, but it names {key}, which needs engine {child.RequiresEngine}"),
            };
        }).Distinct().ToList()));

        // The versions a run would take by a range, whatever the index pins, from a caller below them.
        IEnumerable<RefusedFlow> TakenTooHigh()
        {
            var taken = (from file in usable.Values
                         from named in file.Subflows
                         where Fixed(file, named.Key) is null
                         from p in pools.Where(file.RunsIn)
                         let newest = usable.Values.Where(f => f.FlowId == named.Key && named.Value.Matches(f.Version) && f.RunsIn(p)).MaxBy(f => f.Version)
                         where newest is not null && newest.RequiresEngine > file.RequiresEngine
                         select (Caller: file, Child: newest)).Distinct().ToList();
            if (taken.Count == 0) return Enumerable.Empty<RefusedFlow>();
            // The callers with the lowest engine first. Only a caller below a version leaves it out, and a pinned version is never
            // above its caller, so nothing can leave these out later. A caller that goes leaves out no other version.
            var lowest = taken.Min(t => t.Caller.RequiresEngine);
            return taken.Where(t => t.Caller.RequiresEngine == lowest).GroupBy(t => t.Child.Key).Select(g => new RefusedFlow(g.First().Child, g
                .Select(t => new BrainFlowProblem(BrainFlowValidator.NeedsEngineAboveCaller,
                    $"{t.Child.Key} needs engine {t.Child.RequiresEngine}, but {t.Caller.Key}, which takes it by its range, declares engine {t.Caller.RequiresEngine}")).ToList()));
        }

        // Whether the flow is here is looked up when the run ends: without it, nothing is offered.
        IEnumerable<string> OfferProblems(BrainFlowFile file)
            => CatalogFlowPolicy.NextFlowsOf(specs[file.Key]).Where(id => NextPinOf(file, id) is null)
                .Select(id => $"{file.Key}: no pinned version of {id} for its next_flow");

        // The whole tree below a version, so a child that cannot run takes its callers with it.
        IEnumerable<string> Problems(BrainFlowFile file, string[] path)
        {
            foreach (var problem in OfferProblems(file)) yield return problem;
            // What the flows below do can also decide it for a stage with a call of its own.
            foreach (var stage in RunAgain(file).Where(s => s.SubFlow is null))
                yield return $"{file.Key}, stage '{stage.StageId}': only a person's choice may run this stage again: it changes something";
            if (specs[file.Key] is { UsesRoutes: true } routed)
                foreach (var problem in CatalogFlowPolicy.UncommittedDeliveries(routed, s => DeliversUncommitted(file, s))) yield return $"{file.Key}, {problem}";
            foreach (var stage in specs[file.Key]?.Stages ?? new())
            {
                if (stage.SubFlow is not { } sub) continue;
                var at = $"{file.Key}, stage '{stage.StageId}'";
                if (PinOf(file, sub) is not { } pin)
                {
                    yield return $"{at}: no pinned version of {sub.WorkflowId} for {sub.Version}";
                    continue;
                }
                if (path.Contains(sub.WorkflowId, StringComparer.Ordinal))
                {
                    yield return $"{at}: a cycle back to {sub.WorkflowId}";
                    continue;
                }
                if (path.Length >= MaxDepth)
                {
                    yield return $"{at}: a run has at most {MaxDepth} levels";
                    continue;
                }
                if (!byKey.TryGetValue($"{sub.WorkflowId}@{pin}", out var child))
                {
                    yield return $"{at}: {sub.WorkflowId}@{pin} is not here";
                    if (RunsAgain(file, stage)) yield return $"{at}: only a person's choice may run {sub.WorkflowId}@{pin} again: what it changes is not known";
                    continue;
                }
                foreach (var problem in CallProblems(file, stage, sub, child, specs[file.Key]!)) yield return $"{at}: {problem}";
                foreach (var problem in Problems(child, path.Append(sub.WorkflowId).ToArray())) yield return problem;
            }
        }

        // What the flow of a stage does again, or one below it. A flow that is not here can do anything.
        CatalogFlowPolicy.StageChange ChangeOf(BrainFlowFile file, CatalogStageSpec stage, int level = 1)
            => level < MaxDepth && PinOf(file, stage.SubFlow!) is { } pin && byKey.TryGetValue($"{stage.SubFlow!.WorkflowId}@{pin}", out var child) && specs[child.Key] is { } spec
                ? CatalogFlowPolicy.ChangeOf(spec, s => ChangeOf(child, s, level + 1))
                : CatalogFlowPolicy.StageChange.Other;

        bool Edits(BrainFlowFile file, CatalogStageSpec stage, int level = 1)
            => level < MaxDepth && PinOf(file, stage.SubFlow!) is { } pin && byKey.TryGetValue($"{stage.SubFlow!.WorkflowId}@{pin}", out var child) && specs[child.Key] is { } spec
                && spec.Stages.Any(s => CatalogFlowPolicy.Edits(s, below => Edits(child, below, level + 1)));

        // The flow of a stage, or one below it, delivers what was committed before it. A flow that is not here can do anything.
        bool DeliversUncommitted(BrainFlowFile file, CatalogStageSpec stage, int level = 1)
            => !(level < MaxDepth && PinOf(file, stage.SubFlow!) is { } pin && byKey.TryGetValue($"{stage.SubFlow!.WorkflowId}@{pin}", out var child) && specs[child.Key] is { } spec)
                || CatalogFlowPolicy.DeliversUncommitted(spec, s => DeliversUncommitted(child, s, level + 1));

        // The same rule as for a stage's own calls.
        IReadOnlyList<CatalogStageSpec> RunAgain(BrainFlowFile file)
            => specs[file.Key] is { UsesRoutes: true } spec
                ? CatalogFlowPolicy.RepeatedChanges(spec, s => ChangeOf(file, s),
                    orchestrator: file.RequiresEngine >= CatalogFlowPolicy.OrchestratorRepeatsRefusedSince, childEdits: s => Edits(file, s))
                : Array.Empty<CatalogStageSpec>();

        bool RunsAgain(BrainFlowFile file, CatalogStageSpec stage) => RunAgain(file).Contains(stage);

        IEnumerable<string> CallProblems(BrainFlowFile file, CatalogStageSpec stage, CatalogSubFlow sub, BrainFlowFile child, CatalogFlowSpec caller)
        {
            var (contract, wrong) = ReadContract(child);
            if (specs[child.Key] is not { } spec || contract is null || wrong is not null)
            {
                yield return $"{child.Key} is not made to be called ({BrainFlowKeys.Subflow})";
                yield break;
            }

            var inputs = sub.Inputs ?? new();
            var perTarget = CatalogFlowPolicy.RunsFlowPerTarget(stage);
            foreach (var (name, _) in contract.Inputs.Where(i => i.Value && !inputs.ContainsKey(i.Key) && !(perTarget && CatalogFlowPolicy.TargetInputs.Contains(i.Key))))
                yield return $"{child.Key} needs input '{name}'";
            foreach (var name in inputs.Keys.Where(n => !contract.Inputs.ContainsKey(n)))
                yield return $"{child.Key} does not declare input '{name}'";

            foreach (var (name, declared) in spec.Inputs ?? new())
                if (!inputs.TryGetValue(name, out var given) || !declared.Values.Contains(given, StringComparer.Ordinal))
                    yield return $"{child.Key} needs one of the declared values for input '{name}'";

            // The message that starts a child carries its first step, whichever stages are skipped.
            if (!MayComeFirst(spec).All(s => s is { RequiresApproval: false, SubFlow: null }))
                yield return $"{child.Key} must start with a step of its own, not with an approval or another flow";

            if (!perTarget)
                foreach (var problem in CatalogFlowPolicy.ProblemsWithoutTarget(spec)) yield return $"{child.Key}, {problem}";

            if (perTarget && spec.Stages.Any(CatalogFlowPolicy.RunsFlowPerTarget))
                yield return $"{child.Key} runs a flow per target itself, so it cannot be run once per target";

            var own = spec.Outcomes?.Keys.ToList() ?? new List<string>();
            foreach (var taken in own.Where(o => o is CatalogFlowPolicy.OutcomeEscalated or CatalogFlowPolicy.OutcomeHalted))
                yield return $"{child.Key} declares the outcome '{taken}', which already means that a flow did not finish";
            if (!contract.GivesData && !perTarget && caller.Stages.Any(s => s.ForEach?.FromStage == stage.StageId))
                yield return $"a for_each takes its targets from {child.Key}, which declares no output but its codes";
            if (!caller.UsesRoutes) yield break;
            if (RunsAgain(file, stage))
                yield return $"only a person's choice may run {child.Key} again: it, or a flow it starts, has a stage whose for_each, call or after changes something";
            // Such a stage has one result for all its flows, so an outcome of one of them has no route.
            if (perTarget) yield break;
            own.Add(CatalogFlowPolicy.OutcomeCompleted);
            var routed = stage.Routes?.Keys.Where(k => !CatalogRouteKeys.IsReserved(k)).ToList() ?? new List<string>();
            foreach (var missing in own.Except(routed))
                yield return $"no route for the outcome '{missing}' of {child.Key}";
            foreach (var extra in routed.Except(own).Where(k => k is not (CatalogFlowPolicy.OutcomeEscalated or CatalogFlowPolicy.OutcomeHalted)))
                yield return $"a route for '{extra}', but {child.Key} has no such outcome";
        }
    }

    /// <summary>The stages a run may begin with: every normal one up to the first that cannot be skipped.</summary>
    private static IEnumerable<CatalogStageSpec> MayComeFirst(CatalogFlowSpec spec)
    {
        var normal = spec.Stages.Where(s => !s.OnlyOnFail && !s.Finally).ToList();
        return normal.Take(normal.FindIndex(s => s.When is null) + 1);
    }

    /// <summary>The answer to a start is a step or a question. The gateway cannot take a child there.</summary>
    private static IEnumerable<string> StartProblems(string key, CatalogFlowSpec? spec)
    {
        if (spec is not null && MayComeFirst(spec).FirstOrDefault(s => s.SubFlow is not null) is { } stage)
            yield return $"{key} must not start with another flow: put a step of its own that always runs before stage '{stage.StageId}'";
    }

    /// <summary>What one file can get wrong by itself: how it starts, its own contract, and children it does not list.</summary>
    public static IEnumerable<BrainFlowProblem> ProblemsIn(BrainFlowFile file)
    {
        var (contract, wrong) = ReadContract(file);
        if (wrong is not null)
            yield return new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, $"{BrainFlowKeys.Subflow}: {wrong}");
        // No other flow can start it, so it never has a target.
        if (contract is null && wrong is null && CatalogFlowPolicy.EffectiveSpecOf(file) is { } spec)
            foreach (var problem in CatalogFlowPolicy.ProblemsWithoutTarget(spec)) yield return new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, problem);
        foreach (var problem in StartProblems(file.Key, CatalogFlowPolicy.EffectiveSpecOf(file)))
            yield return new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, problem);
        foreach (var sub in SubFlowsOf(CatalogFlowPolicy.EffectiveSpecOf(file)))
            if (!file.Subflows.TryGetValue(sub.WorkflowId, out var listed) || listed.ToString() != sub.Version)
                yield return new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, $"requires.flows must list {sub.WorkflowId} as {sub.Version}");
        foreach (var id in CatalogFlowPolicy.NextFlowsOf(CatalogFlowPolicy.EffectiveSpecOf(file)).Where(id => !file.Subflows.ContainsKey(id)))
            yield return new BrainFlowProblem(BrainFlowValidator.InvalidSubFlow, $"requires.flows must list {id}, the next_flow of an end");
    }

    /// <summary>Which of <see cref="CatalogFlowPolicy.TargetInputs"/> the flow declares.</summary>
    public static List<string> TargetInputsOf(BrainFlowFile file)
        => ReadContract(file).Contract is { } contract ? CatalogFlowPolicy.TargetInputs.Where(contract.Inputs.ContainsKey).ToList() : new();

    /// <summary>The schema checks the shape; this checks what it cannot say.</summary>
    private static (Contract? Contract, string? Problem) ReadContract(BrainFlowFile file)
    {
        if (JsonNode.Parse(file.Json)?["customProperties"]?[BrainFlowKeys.Subflow] is not { } node) return (null, null);
        try
        {
            var inputs = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var row in node["inputs"]!.AsArray())
                if (!inputs.TryAdd(row!["name"]!.GetValue<string>(), row["required"]!.GetValue<bool>())) return (null, "an input is listed twice");
            var outputs = node["outputs"]!.AsArray();
            if (outputs.Select(o => o!["name"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != outputs.Count)
                return (null, "an output is listed twice");
            return outputs.Any(o => o!["codes"] is not null) ? (new Contract(inputs, outputs.Any(o => o!["codes"] is null)), null) : (null, "one output lists its codes");
        }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException)
        {
            return (null, "it does not have the shape the schema asks for");
        }
    }
}
