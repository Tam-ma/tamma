using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.FlowRunner;

/// <summary>
/// <c>Tamma.FlowRunner</c>: runs a Brain flow definition file with no live cell.
/// <code>
/// dotnet run --project apps/tamma-elsa/tools/Tamma.FlowRunner -- &lt;command&gt; [options]
///
///   dry-run  --definition &lt;file&gt; [--engine N] [--break &lt;activity&gt;…|--step] [--title t] [--label l]… [--protocol v1|v2|v3] [--stubs <stubs.json>] [--capability <name>]… [--input <name=value>]… [--views]
///   sandbox  --definition &lt;file&gt; --script &lt;replies.json&gt; [--engine N] [--break …|--step] [--store memory]
///   replay   --definition &lt;file&gt; --recording &lt;run.jsonl&gt; [--against &lt;file&gt;] [--engine N]
///   manifest         --flows &lt;dir&gt;
///   delivers-changes --flows &lt;dir&gt; [--enabled &lt;enabled.json&gt;] [--baseline &lt;dir&gt;] [--newly-admitted &lt;flow@version,...&gt;] [--format json|markdown] [--flows-commit &lt;sha&gt;]
///   batch            --out &lt;dir&gt; [--parallel N]
/// </code>
/// Events go to stdout as JSON lines; control lines are read from stdin while paused.
/// </summary>
public static class Program
{
    public const int ExitOk = 0;
    public const int ExitDifferences = 1;
    /// <summary>A run in a batch that threw; on its own it would have crashed the process.</summary>
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;
    public const int ExitNeedsNewerEngine = 3;
    public const int ExitUnknown = 3;
    public const int ExitNotFinished = 4;
    public const int ExitRefused = 4;

    public static Task<int> Main(string[] args) => RunAsync(args, Console.In, Console.Out, Console.Error, CancellationToken.None);

    public static async Task<int> RunAsync(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        try
        {
            return await RunCommandAsync(args, stdin, stdout, stderr, ct).ConfigureAwait(false);
        }
        catch (DefinitionLoadException e)
        {
            await stderr.WriteLineAsync(e.Message).ConfigureAwait(false);
            return ExitUsage;
        }
    }

    /// <summary>A file that is missing, not readable, or not in the expected shape.</summary>
    private static bool IsUnreadable(Exception e)
        => e is FormatException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException
            or ArgumentException; // a key given twice

    private static async Task<int> RunCommandAsync(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (UsageException e)
        {
            await stderr.WriteLineAsync($"{e.Message}\n\n{Options.Usage}").ConfigureAwait(false);
            return ExitUsage;
        }

        if (options.Command == "batch")
            return await Batch.RunAsync(options.OutDir!, options.Parallel, stdin, stdout, stderr, ct).ConfigureAwait(false);

        if (options.Command == "manifest")
        {
            try
            {
                var files = BrainFlowCatalog.LoadDirectory(options.FlowsDir!);
                await stdout.WriteAsync(ManifestText(files)).ConfigureAwait(false);
                return ExitOk;
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                await stderr.WriteLineAsync($"cannot read the flows: {e.Message}").ConfigureAwait(false);
                return ExitUsage;
            }
        }

        if (options.Command == "delivers-changes")
        {
            if (BrainFlowDeliveryAudit.ValidateInputPaths(options.FlowsDir!, options.EnabledPath, options.BaselineDir) is { } pathError)
            {
                await stderr.WriteLineAsync(pathError).ConfigureAwait(false);
                return ExitUsage;
            }

            var services = BrainFlowLoader.PrivateServices();
            var read = BrainFlowDeliveryAudit.ReadDirectory(options.FlowsDir!, services);
            if (read.Errors.Count > 0)
            {
                foreach (var err in read.Errors)
                    await stderr.WriteLineAsync(err).ConfigureAwait(false);
                return ExitUsage;
            }

            var files = read.Files;

            IReadOnlyDictionary<string, bool>? enabledBrain = null;
            if (options.EnabledPath is not null)
            {
                try
                {
                    enabledBrain = LoadEnabledBrain(options.EnabledPath, files.Select(f => f.FlowId).ToHashSet(StringComparer.Ordinal));
                }
                catch (Exception e) when (IsUnreadable(e))
                {
                    await stderr.WriteLineAsync($"cannot read --enabled: {e.Message}").ConfigureAwait(false);
                    return ExitUsage;
                }
            }

            BrainFlowDeliveryAudit.RepoSnapshot? baseline = null;
            if (options.BaselineDir is not null)
            {
                try
                {
                    baseline = ReadBaseline(options.BaselineDir, services);
                }
                catch (Exception e)
                {
                    await stderr.WriteLineAsync($"cannot read --baseline: {e.Message}").ConfigureAwait(false);
                    return ExitUsage;
                }
            }

            IReadOnlyList<BrainFlowDeliveryAudit.FlowResult> results;
            try
            {
                results = BrainFlowDeliveryAudit.InspectAll(files);
                if (baseline is not null)
                    BrainFlowDeliveryAudit.InspectAll(baseline.Files);
            }
            catch (BrainFlowDeliveryAudit.MissingChildFlowException e)
            {
                await stderr.WriteLineAsync(e.Message).ConfigureAwait(false);
                return ExitFailed;
            }
            catch (FormatException e)
            {
                await stderr.WriteLineAsync($"invalid flow definition: {e.Message}").ConfigureAwait(false);
                return ExitUsage;
            }

            IReadOnlyList<RefusedEntry>? refused = null;
            var blockingUnknown = false;
            var blockingRefused = false;
            var stderrLines = new List<string>();

            if (enabledBrain is not null)
            {
                var headSnapshot = BrainFlowDeliveryAudit.RepoSnapshot.From(read, enabledBrain);
                var refusedList = new List<RefusedEntry>();

                foreach (var r in results)
                {
                    if (!headSnapshot.IsEnabled(r.FlowId))
                        continue;

                    var hasUnknown = r.Unknown.Count > 0;
                    var canChangeFiles = r.CanChangeFiles;
                    if (!hasUnknown && !canChangeFiles)
                        continue;

                    IReadOnlyList<string> baselineChanges = baseline is not null
                        ? BrainFlowDeliveryAudit.BaselineBlockingReasons(r, headSnapshot, baseline, options.NewlyAdmitted)
                        : Array.Empty<string>();
                    var blocking = baseline is null || baselineChanges.Count > 0;

                    var status = hasUnknown ? "unknown" : "failing";
                    if (hasUnknown && blocking) blockingUnknown = true;
                    if (canChangeFiles && blocking) blockingRefused = true;

                    refusedList.Add(new RefusedEntry(
                        r,
                        status,
                        blocking,
                        r.RefusedPools,
                        r.ChangesFiles,
                        r.Unknown,
                        baselineChanges));

                    var knownFileChanges = r.ChangesFiles
                        .Where(c => c.Reason != BrainFlowDeliveryAudit.FileChangeReasons.Unknown)
                        .ToList();
                    var hasKnownFileChange = knownFileChanges.Count > 0;
                    var suffix = blocking ? string.Empty : " (existing in baseline, non-blocking)";
                    var label = hasUnknown && hasKnownFileChange
                        ? $"FAILING+UNKNOWN{suffix}"
                        : hasUnknown ? $"UNKNOWN{suffix}" : $"FAILING{suffix}";

                    string causes;
                    if (hasUnknown && hasKnownFileChange)
                    {
                        var unkText = string.Join("; ", r.Unknown.Select(BrainFlowDeliveryAudit.DescribeUnknown));
                        var fcText = string.Join("; ", knownFileChanges.Select(BrainFlowDeliveryAudit.DescribeFileChange));
                        causes = $"unknown: {unkText}; changes files: {fcText}";
                    }
                    else if (hasUnknown)
                    {
                        causes = string.Join("; ", r.Unknown.Select(BrainFlowDeliveryAudit.DescribeUnknown));
                    }
                    else
                    {
                        causes = string.Join("; ", knownFileChanges.Select(BrainFlowDeliveryAudit.DescribeFileChange));
                    }
                    var baselineSuffix = baseline is not null && baselineChanges.Count > 0
                        ? $" Change compared with baseline: {string.Join("; ", baselineChanges)}."
                        : string.Empty;
                    stderrLines.Add($"{label} {r.FlowId}@{r.Version}: {causes}.{baselineSuffix} {BrainFlowDeliveryAudit.MissingCapabilityMessage}");
                }

                refused = refusedList;
            }
            else
            {
                blockingUnknown = results.Any(r => r.Unknown.Count > 0);
            }

            var outputText = options.Format == "markdown"
                ? DeliversChangesMarkdown(results, enabledBrain, options.FlowsCommit)
                : DeliversChangesText(results, refused);
            await stdout.WriteAsync(outputText).ConfigureAwait(false);
            foreach (var line in stderrLines)
                await stderr.WriteLineAsync(line).ConfigureAwait(false);

            if (blockingUnknown) return ExitUnknown;
            if (blockingRefused) return ExitRefused;
            return ExitOk;
        }

        BrainFlowFile flow;
        IReadOnlyList<BrainFlowFile> library;
        try
        {
            flow = LoadDefinition(options.Definition!);
            library = LoadLibrary(flow, options.Definition!, options.FlowsDir);
            flow = WithCalls(flow, library);
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            await stderr.WriteLineAsync($"cannot read the definition: {e.Message}").ConfigureAwait(false);
            return ExitUsage;
        }

        var engine = options.Engine ?? BrainEngine.ApiVersion;
        var sink = new EventSink(stdout, flow.FlowId, flow.Version.ToString(), engine, options.Against is null ? null : "a");
        if (EngineRefusal(flow, engine) is { } refusal)
        {
            sink.Emit("run.finished", refusal);
            return ExitNeedsNewerEngine;
        }

        var commands = options.Breakpoints.Count > 0 || options.Step ? RunControl.ReadLines(stdin) : null;
        var control = new RunControl(options.Breakpoints, options.Step, commands);

        switch (options.Command)
        {
            case "dry-run":
            {
                var stubs = StubOverrides.None;
                try
                {
                    if (options.Stubs is not null)
                        stubs = StubOverrides.Load(await File.ReadAllTextAsync(options.Stubs, ct).ConfigureAwait(false));
                }
                catch (Exception e) when (IsUnreadable(e))
                {
                    await stderr.WriteLineAsync($"cannot read the stubs: {e.Message}").ConfigureAwait(false);
                    return ExitUsage;
                }
                // The stub repeats a step per target, so a flow that needs that can start.
                var repeats = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f)?.Stages.Any(s => s is { ForEach: not null, SubFlow: null }) == true);
                // And the driver reports a child per target.
                var perTarget = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f)?.Stages.Any(CatalogFlowPolicy.RunsFlowPerTarget) == true);
                // It also answers for calls, and never fills a text.
                var calls = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.NeedsCallsAndFill(spec));
                // And for a panel: every seat approves, unless a stub says otherwise.
                var seats = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.NeedsSeats(spec));
                // It runs no model, so a prompt changes nothing.
                var prompts = library.Prepend(flow).Any(f => BrainPrompts.NamesIn(CatalogFlowPolicy.EffectiveSpecOf(f)).Any());
                // It answers for every call alike, and has no lists to read.
                var dataCalls = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.NeedsDataCalls(spec));
                var releases = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.PublishesRelease(spec));
                // It does nothing at all, so it also changes nothing.
                var readOnly = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.NeedsReadOnly(spec));
                var prDelivery = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.NeedsPrDelivery(spec));
                var teardown = library.Prepend(flow).Any(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec && CatalogFlowPolicy.TearsDownPreview(spec));
                // A step's sample outputs always bring a question, so it never has to say what settled one.
                var untilAnswered = library.Prepend(flow).Any(BrainFlowValidator.AsksUntilAnswered);
                var callCapabilities = library.Prepend(flow).SelectMany(f => CatalogFlowPolicy.EffectiveSpecOf(f) is { } spec ? CatalogFlowPolicy.CallCapabilities(spec) : Array.Empty<string>());
                var capabilities = options.Capabilities
                    .Union(callCapabilities)
                    .Union(untilAnswered ? new[] { BrainCellCapabilities.RequirementsSettledBy } : Array.Empty<string>())
                    .Union(teardown ? new[] { BrainCellCapabilities.PreviewTeardown } : Array.Empty<string>())
                    .Union(prDelivery ? new[] { BrainCellCapabilities.PrDelivery } : Array.Empty<string>())
                    .Union(readOnly ? new[] { BrainCellCapabilities.ReadOnlySteps } : Array.Empty<string>())
                    .Union(releases ? new[] { BrainCellCapabilities.ReleasePublish } : Array.Empty<string>())
                    .Union(dataCalls ? new[] { BrainCellCapabilities.DataCalls } : Array.Empty<string>())
                    .Union(prompts ? new[] { BrainCellCapabilities.StagePrompts } : Array.Empty<string>())
                    .Union(seats ? new[] { BrainCellCapabilities.Seats } : Array.Empty<string>())
                    .Union(perTarget ? new[] { BrainCellCapabilities.ForEachFlows } : Array.Empty<string>())
                    .Union(repeats ? new[] { BrainCellCapabilities.ForEach } : Array.Empty<string>())
                    .Union(calls ? new[] { BrainCellCapabilities.CallsAndFill } : Array.Empty<string>()).ToList();
                var start = new StartSpec(options.Title, options.Labels, options.Protocol, capabilities, null, options.Inputs);
                var client = new StubClient(library.Prepend(flow).ToList(), stubs, sink);
                Driver.Result result;
                try
                {
                    result = await RunOneAsync(flow, library, sink, control, client, start, ct, options.Views).ConfigureAwait(false);
                }
                catch (FormatException e)
                {
                    await stderr.WriteLineAsync($"cannot use the stubs: {e.Message}").ConfigureAwait(false);
                    return ExitUsage;
                }
                foreach (var step in stubs.Unused)
                    await stderr.WriteLineAsync($"the override for '{step}' was never used: the run did not reach that step").ConfigureAwait(false);
                return ExitFor(result);
            }
            case "sandbox":
            {
                (StartSpec Start, List<ClientReply> Replies) script;
                try
                {
                    script = ScriptClient.Load(await File.ReadAllTextAsync(options.Script!, ct).ConfigureAwait(false));
                }
                catch (Exception e) when (IsUnreadable(e))
                {
                    await stderr.WriteLineAsync($"cannot read the script: {e.Message}").ConfigureAwait(false);
                    return ExitUsage;
                }
                var result = await RunOneAsync(flow, library, sink, control, new ScriptClient(script.Replies, sink), script.Start, ct).ConfigureAwait(false);
                return ExitFor(result);
            }
            case "replay":
                return await ReplayAsync(options, flow, library, sink, control, stdout, stderr, ct).ConfigureAwait(false);
            default:
                await stderr.WriteLineAsync(Options.Usage).ConfigureAwait(false);
                return ExitUsage;
        }
    }

    private static async Task<int> ReplayAsync(
        Options options, BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library, EventSink sink, RunControl control,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        Recording recording;
        try
        {
            recording = Recording.Parse(await File.ReadAllLinesAsync(options.Recording!, ct).ConfigureAwait(false));
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            await stderr.WriteLineAsync($"cannot read the recording: {e.Message}").ConfigureAwait(false);
            return ExitUsage;
        }

        var results = new List<Driver.Result>
        {
            await RunOneAsync(flow, library, sink, control, new ScriptClient(recording.Replies, sink, recording.Listed), recording.Start, ct).ConfigureAwait(false),
        };
        var left = Outcomes(sink);
        IReadOnlyList<StepOutcome> expected = recording.Outcomes;
        string expectedLabel = "recorded", actualLabel = $"{flow.Version}";
        IReadOnlyList<StepOutcome> actual = left;
        StepOutcome? expectedEnd = recording.End, actualEnd = End(sink);

        if (options.Against is not null)
        {
            BrainFlowFile other;
            IReadOnlyList<BrainFlowFile> otherLibrary;
            try
            {
                other = LoadDefinition(options.Against);
                otherLibrary = LoadLibrary(other, options.Against, options.FlowsDir);
                other = WithCalls(other, otherLibrary);
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                await stderr.WriteLineAsync($"cannot read --against: {e.Message}").ConfigureAwait(false);
                return ExitUsage;
            }
            var otherSink = new EventSink(stdout, other.FlowId, other.Version.ToString(), sink.Engine, "b");
            if (EngineRefusal(other, sink.Engine) is { } refusal)
            {
                otherSink.Emit("run.finished", refusal);
                return ExitNeedsNewerEngine;
            }
            results.Add(await RunOneAsync(
                other, otherLibrary, otherSink, RunControl.None, new ScriptClient(recording.Replies, otherSink, recording.Listed), recording.Start, ct).ConfigureAwait(false));
            expected = left;
            actual = Outcomes(otherSink);
            (expectedEnd, actualEnd) = (actualEnd, End(otherSink));
            expectedLabel = $"a:{flow.Version}";
            actualLabel = $"b:{other.Version}";
        }

        var diffs = OutcomeDiff.Compare(expected, expectedEnd, actual, actualEnd);
        foreach (var d in diffs) sink.Emit("replay.diff", OutcomeDiff.ToJson(d, expectedLabel, actualLabel));
        sink.Emit("replay.summary", new JsonObject
        {
            ["compared"] = new JsonArray(expectedLabel, actualLabel),
            ["steps"] = new JsonArray(expected.Count, actual.Count),
            ["differences"] = diffs.Count,
            ["run_status"] = new JsonArray(results.Select(x => (JsonNode)x.Status).ToArray()),
        });
        // Differences win; without any, a run that did not finish means the comparison is only partial.
        return diffs.Count > 0 ? ExitDifferences : results.Select(ExitFor).FirstOrDefault(code => code != ExitOk, ExitOk);
    }

    private static StepOutcome? End(EventSink sink)
        => sink.Written.LastOrDefault(l => l["type"]?.GetValue<string>() == "run.finished") is { } line ? StepOutcome.EndOf(line) : null;

    private static IReadOnlyList<StepOutcome> Outcomes(EventSink sink)
        => sink.Written.Where(l => l["type"]?.GetValue<string>() == "stage.finished").Select(StepOutcome.From).ToList();

    public static async Task<Driver.Result> RunOneAsync(
        BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library, EventSink sink, RunControl control, IStepClient client, StartSpec start,
        CancellationToken ct, bool views = false)
    {
        FlowHost started;
        try
        {
            started = await FlowHost.StartAsync(flow, library, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DefinitionLoadException($"{flow.Key} does not load: {e.Message}", e);
        }
        await using var host = started;
        host.Scope.Sink = sink;
        host.Scope.Control = control;
        return await new Driver(host, sink, client, views).RunAsync(start, ct).ConfigureAwait(false);
    }

    /// <summary>The folder's release manifest, with every workflow the bridge starts.</summary>
    private static string ManifestText(IReadOnlyList<BrainFlowFile> files)
    {
        var manifest = JsonNode.Parse(BrainReleaseManifest.For(BrainCellOptions.DefaultPackVersion, files).ToFileText())!.AsObject();
        var newest = files.GroupBy(f => f.FlowId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.MaxBy(f => f.Version), StringComparer.Ordinal);
        manifest["roots"] = new JsonArray(ElsaBrainCellBridgeService.RootWorkflows.Values
            .Union(newest.Values.Where(f => BrainCellFlowRegistry.IsCatalogFlow(f!.FlowId) && !f.OnlyForFlows).Select(f => f!.FlowId).Order(StringComparer.Ordinal), StringComparer.Ordinal)
            .Select(flow => (Flow: flow, Workflow: Driver.RootWorkflowIdFor(flow)!))
            .Select(w => (JsonNode)new JsonObject
            {
                ["workflow_id"] = w.Workflow,
                ["flow_id"] = w.Flow,
                ["desktop_only"] = BrainCellFlowRegistry.IsDesktopOnly(w.Workflow, newest.GetValueOrDefault(w.Flow)),
            }).ToArray());
        manifest["children"] = new JsonArray(ElsaBrainCellBridgeService.ChildWorkflows
            .Concat(newest.Values.Where(f => BrainCellFlowRegistry.IsCatalogFlow(f!.FlowId) && f.OnlyForFlows)
                .Select(f => KeyValuePair.Create(f!.FlowId, f.FlowId)).OrderBy(f => f.Key, StringComparer.Ordinal))
            .Select(w => (JsonNode)new JsonObject
        {
            ["workflow_id"] = w.Key,
            ["flow_id"] = w.Value,
        }).ToArray());
        return manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private sealed record RefusedEntry(
        BrainFlowDeliveryAudit.FlowResult Flow,
        string Status,
        bool Blocking,
        IReadOnlyList<string> Pools,
        IReadOnlyList<BrainFlowDeliveryAudit.FileChange> ChangesFiles,
        IReadOnlyList<BrainFlowDeliveryAudit.UnknownEntry> Unknown,
        IReadOnlyList<string> BaselineChanges);

    private static BrainFlowDeliveryAudit.RepoSnapshot ReadBaseline(string baselineDir, IServiceProvider services)
    {
        var full = Path.GetFullPath(baselineDir);
        if (BrainFlowDeliveryAudit.IsSymlink(full))
            throw new FormatException($"symlink is not allowed: '{baselineDir}'");
        if (!Directory.Exists(full))
            throw new FormatException($"folder does not exist: '{baselineDir}'");

        var brainDir = Path.Combine(full, "brain");
        var enabledPath = Path.Combine(full, "enabled.json");
        if (BrainFlowDeliveryAudit.IsSymlink(enabledPath))
            throw new FormatException("baseline enabled.json must not be a symlink");
        if (!File.Exists(enabledPath))
            throw new FormatException("baseline is missing enabled.json");

        var read = BrainFlowDeliveryAudit.ReadDirectory(brainDir, services);
        if (read.Errors.Count > 0)
            throw new FormatException(string.Join("; ", read.Errors));

        var knownIds = read.Files.Select(f => f.FlowId).ToHashSet(StringComparer.Ordinal);
        var enabledBrain = LoadEnabledBrain(enabledPath, knownIds);
        return BrainFlowDeliveryAudit.RepoSnapshot.From(read, enabledBrain);
    }

    /// <summary>Deterministic JSON report of file-changing capabilities, unknown entries, per-pool results, and refusals.</summary>
    private static string DeliversChangesText(
        IReadOnlyList<BrainFlowDeliveryAudit.FlowResult> results,
        IReadOnlyList<RefusedEntry>? refused)
    {
        static JsonArray ChangesArray(IReadOnlyList<BrainFlowDeliveryAudit.FileChange> items)
            => new(items.Select(fc => (JsonNode)new JsonObject
            {
                ["stage"] = fc.Stage,
                ["tool"] = fc.Tool,
                ["reason"] = fc.Reason,
                ["effect"] = fc.Effect,
                ["via"] = new JsonArray(fc.Via.Select(v => (JsonNode)v).ToArray()),
            }).ToArray());

        static JsonArray UnknownArray(IReadOnlyList<BrainFlowDeliveryAudit.UnknownEntry> items)
            => new(items.Select(u => (JsonNode)new JsonObject
            {
                ["stage"] = u.Stage,
                ["tool"] = u.Tool,
                ["effect"] = u.Effect,
                ["via"] = new JsonArray(u.Via.Select(v => (JsonNode)v).ToArray()),
            }).ToArray());

        static JsonArray PoolsArray(IReadOnlyList<BrainFlowDeliveryAudit.PoolResult> pools)
            => new(pools.Select(p => (JsonNode)new JsonObject
            {
                ["pool"] = p.Pool.ToWire(),
                ["refused"] = p.CanChangeFiles,
                ["changes_files"] = ChangesArray(p.ChangesFiles),
                ["unknown"] = UnknownArray(p.Unknown),
            }).ToArray());

        var doc = new JsonObject
        {
            ["format"] = 1,
            ["engine"] = BrainEngine.ApiVersion,
            ["flows"] = new JsonArray(results.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.FlowId,
                ["version"] = r.Version.ToString(),
                ["can_change_files"] = r.CanChangeFiles,
                ["delivers_changes"] = r.DeliversChanges,
                ["changes_files"] = ChangesArray(r.ChangesFiles),
                ["unknown"] = UnknownArray(r.Unknown),
                ["pools"] = PoolsArray(r.Pools),
            }).ToArray()),
        };
        if (refused is not null)
        {
            doc["refused"] = new JsonArray(refused.Select(entry => (JsonNode)new JsonObject
            {
                ["id"] = entry.Flow.FlowId,
                ["version"] = entry.Flow.Version.ToString(),
                ["status"] = entry.Status,
                ["blocking"] = entry.Blocking,
                ["pools"] = new JsonArray(entry.Pools.Select(p => (JsonNode)p).ToArray()),
                ["message"] = BrainFlowDeliveryAudit.MissingCapabilityMessage,
                ["changes_files"] = ChangesArray(entry.ChangesFiles),
                ["unknown"] = UnknownArray(entry.Unknown),
                ["baseline_changes"] = new JsonArray(entry.BaselineChanges.Select(b => (JsonNode)b).ToArray()),
            }).ToArray());
        }
        return doc.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>Sorted, stable Markdown report for every flow version in a flows repository.</summary>
    private static string DeliversChangesMarkdown(
        IReadOnlyList<BrainFlowDeliveryAudit.FlowResult> results,
        IReadOnlyDictionary<string, bool>? enabledBrain,
        string? flowsCommit)
    {
        static string EscapeCell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

        var sb = new System.Text.StringBuilder();
        var commit = string.IsNullOrWhiteSpace(flowsCommit) ? "(unspecified)" : flowsCommit;
        var cleanCount = results.Count(r => !r.CanChangeFiles && r.Unknown.Count == 0);
        var refusedOnlyCount = results.Count(r => r.CanChangeFiles && r.Unknown.Count == 0);
        var unknownCount = results.Count(r => r.Unknown.Count > 0);
        var onCount = enabledBrain is null ? results.Count : results.Count(r => !enabledBrain.TryGetValue(r.FlowId, out var on) || on);

        sb.AppendLine("# Brain Flows File-Change Audit Report");
        sb.AppendLine();
        sb.AppendLine($"- Flows commit: `{commit}`");
        sb.AppendLine($"- Engine version: `{BrainEngine.ApiVersion}`");
        sb.AppendLine($"- Total versions: `{results.Count}` (`{onCount}` on, `{results.Count - onCount}` off) — `{cleanCount}` clean, `{refusedOnlyCount}` refused, `{unknownCount}` unknown");
        sb.AppendLine();
        sb.AppendLine("Regenerate from a clean checkout of the flows repository (exits 4 without `--baseline` while enabled versions are refused):");
        sb.AppendLine();
        sb.AppendLine("```sh");
        sb.AppendLine($"dotnet run --project apps/tamma-elsa/tools/Tamma.FlowRunner -- delivers-changes --flows <flows-dir>/brain --enabled <flows-dir>/enabled.json --format markdown --flows-commit {commit} > apps/tamma-elsa/tools/Tamma.FlowRunner/flows-audit.md");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("| Flow | Version | Enabled | Result | Reasons |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");

        foreach (var r in results)
        {
            var isOn = enabledBrain is null || !enabledBrain.TryGetValue(r.FlowId, out var on) || on;
            var onOff = isOn ? "on" : "off";
            var verdict = r.Unknown.Count > 0 ? "unknown" : r.CanChangeFiles ? "refused" : "clean";

            string reasons;
            if (verdict == "clean")
            {
                reasons = "-";
            }
            else
            {
                var parts = r.ChangesFiles.Select(c =>
                {
                    var stagePrefix = string.IsNullOrEmpty(c.Stage) ? string.Empty : $"{c.Stage}:";
                    var viaSuffix = c.Via.Count > 0 ? $" (via {string.Join(" -> ", c.Via)})" : string.Empty;
                    return $"{stagePrefix}{c.Tool} [{c.Reason}]{viaSuffix}";
                });
                reasons = string.Join("; ", parts);
            }

            sb.AppendLine($"| {EscapeCell(r.FlowId)} | {EscapeCell(r.Version.ToString())} | {onOff} | {verdict} | {EscapeCell(reasons)} |");
        }

        return sb.ToString();
    }

    private static IReadOnlyDictionary<string, bool> LoadEnabledBrain(string path, IReadOnlySet<string> knownFlowIds)
    {
        var text = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(path));
        JsonNames.RequireUnique(text);
        var root = JsonNode.Parse(text) as JsonObject
            ?? throw new FormatException("enabled file must be a JSON object");

        foreach (var (sectionName, sectionNode) in root)
        {
            if (sectionName is not ("brain" or "lite" or "desktop"))
                throw new FormatException($"unknown section '{sectionName}' (expected brain, lite, or desktop)");
            if (sectionNode is not JsonObject sectionObj)
                throw new FormatException($"section '{sectionName}' must be a JSON object of flow id -> true/false");
            foreach (var (id, val) in sectionObj)
            {
                if (string.IsNullOrWhiteSpace(id))
                    throw new FormatException($"section '{sectionName}' contains an empty flow id");
                if (val is not JsonValue jv || jv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                    throw new FormatException($"section '{sectionName}', flow '{id}': value must be true or false");
            }
        }

        var brain = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (root["brain"] is JsonObject brainSection)
        {
            foreach (var (id, val) in brainSection)
            {
                if (!knownFlowIds.Contains(id))
                    throw new FormatException($"section 'brain' names unknown flow '{id}'");
                brain[id] = val!.GetValue<bool>();
            }
        }
        return brain;
    }

    /// <summary>Why <paramref name="flow"/> cannot run on <paramref name="engine"/>, or null when it can.</summary>
    public static JsonObject? EngineRefusal(BrainFlowFile flow, int engine)
    {
        var needed = flow.RequiresEngine;
        var because = $"requires.engine is >={flow.RequiresEngine}";
        foreach (var type in BrainActivityCatalog.ActivityTypesIn(flow.Json).Distinct(StringComparer.Ordinal))
        {
            var since = BrainEngine.Since(type);
            if (since <= needed) continue;
            needed = since;
            because = $"{type} needs engine {since}";
        }
        if (needed <= engine) return null;
        return new JsonObject
        {
            ["status"] = "needs_newer_cell",
            ["required_engine"] = needed,
            ["detail"] = $"needs cell engine >= {needed} ({because}); target engine is {engine}",
            ["interactions"] = 0,
        };
    }

    private static int ExitFor(Driver.Result result) => result.Status switch
    {
        "finished" or "aborted" => ExitOk,
        "needs_newer_cell" => ExitNeedsNewerEngine,
        "not_a_root" => ExitUsage,
        _ => ExitNotFinished,
    };

    /// <summary>Reads a definition file; when it sits at <c>&lt;id&gt;/&lt;semver&gt;.json</c> its path is checked too.</summary>
    public static BrainFlowFile LoadDefinition(string path)
    {
        var full = Path.GetFullPath(path);
        var json = File.ReadAllText(full);
        var relative = $"{Path.GetFileName(Path.GetDirectoryName(full))}/{Path.GetFileName(full)}";
        var parsed = BrainFlowCatalog.Parse(json);
        return relative == parsed.Path ? BrainFlowCatalog.Parse(json, relative) : parsed;
    }

    /// <summary>The exact versions of its children are next to the library (<c>subflows/lock.json</c>), not in the definition.</summary>
    private static BrainFlowFile WithCalls(BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library)
        => library.FirstOrDefault(f => f.Key == flow.Key) is { } listed ? flow with { Calls = listed.Calls } : flow;

    /// <summary>
    /// Every flow version the run may pin as a sub-flow: <c>--flows &lt;dir&gt;</c>, else the
    /// definitions folder the file sits in (<c>…/definitions/&lt;id&gt;/x.y.z.json</c>). The runner has
    /// no flows of its own, so a flow that starts sub-flows needs one of the two.
    /// </summary>
    public static IReadOnlyList<BrainFlowFile> LoadLibrary(BrainFlowFile flow, string definition, string? flowsDir)
    {
        if (flowsDir is not null) return BrainFlowCatalog.LoadDirectory(flowsDir);
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(definition)));
        if (parent is not null && Path.GetFileName(parent) == "definitions" && Directory.Exists(parent))
            return BrainFlowCatalog.LoadDirectory(parent);
        // A flow it only offers at its end need not be here.
        var started = flow.Subflows.Keys.Where(id => !BrainFlowSubflows.IsOnlyOffered(flow, id)).ToList();
        if (started.Count > 0)
            throw new FormatException($"{flow.Key} starts {string.Join(", ", started)}, and the runner has no flows of its own: "
                + "pass --flows <dir>, or keep the file in a definitions folder (definitions/<id>/<x.y.z>.json)");
        return Array.Empty<BrainFlowFile>();
    }
}

public sealed class UsageException(string message) : Exception(message);

/// <summary>A definition that parses but that Elsa cannot load.</summary>
public sealed class DefinitionLoadException(string message, Exception inner) : Exception(message, inner);

/// <summary>The parsed command line.</summary>
public sealed record Options
{
    public const string Usage = """
        usage: Tamma.FlowRunner <command> [options]

          dry-run   --definition <file> [--engine N] [--break <activity>]... [--step]
                    [--title <text>] [--label <label>]... [--protocol v1|v2|v3] [--flows <dir>]
                    [--stubs <stubs.json>] [--capability <name>]... [--input <name=value>]... [--views]
          sandbox   --definition <file> --script <replies.json> [--engine N] [--break <activity>]... [--step]
                    [--store memory] [--flows <dir>]
          replay    --definition <file> --recording <run.jsonl> [--against <file>] [--engine N] [--flows <dir>]
          manifest         --flows <dir>
          delivers-changes --flows <dir> [--enabled <enabled.json>] [--baseline <dir>]
                           [--newly-admitted <flow@version,...>] [--format json|markdown] [--flows-commit <sha>]
          batch            --out <dir> [--parallel N]

        Events are JSON lines on stdout. While paused at a breakpoint, stdin takes:
          resume | step | abort | breakpoints [<activity> ...]
        A batch reads one dry run per stdin line, {"id": "...", "args": ["dry-run", ...]}, and writes
        <out>/<id>.jsonl for each, plus one stdout line {"id", "exit", "stderr"} as it ends.
        Exit codes: 0 ok, 1 replay differences or child graph error, 2 usage or invalid definition, 3 needs a newer engine or unknown tool/action name, 4 run did not finish or refused by --enabled.
        """;

    public required string Command { get; init; }
    public string? Definition { get; init; }
    public string? Script { get; init; }
    public string? Recording { get; init; }
    public string? Stubs { get; init; }
    public string? Against { get; init; }
    public string? FlowsDir { get; init; }
    public string? EnabledPath { get; init; }
    public string? BaselineDir { get; init; }
    public IReadOnlySet<string> NewlyAdmitted { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public string Format { get; init; } = "json";
    public string? FlowsCommit { get; init; }
    public string? OutDir { get; init; }
    public int Parallel { get; init; } = Environment.ProcessorCount;
    public int? Engine { get; init; }
    public IReadOnlyList<string> Breakpoints { get; init; } = Array.Empty<string>();
    public bool Step { get; init; }
    public string Title { get; init; } = StartSpec.Default.Title;
    public IReadOnlyList<string> Labels { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string>? Inputs { get; init; }
    public bool Views { get; init; }
    public string Protocol { get; init; } = StartSpec.Default.ProtocolVersion;

    public static Options Parse(string[] args)
    {
        if (args.Length == 0) throw new UsageException("no command");
        var command = args[0];
        if (command is not ("dry-run" or "sandbox" or "replay" or "manifest" or "delivers-changes" or "batch"))
            throw new UsageException($"unknown command '{command}'");

        string? definition = null, script = null, recording = null, against = null, flows = null, enabled = null, baseline = null, format = null, flowsCommit = null, title = null, protocol = null, store = null, stubs = null, outDir = null;
        int? engine = null, parallel = null;
        var breaks = new List<string>();
        var labels = new List<string>();
        var capabilities = new List<string>();
        var newlyAdmitted = new HashSet<string>(StringComparer.Ordinal);
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedOptions = new List<string>();
        var step = false;
        var views = false;
        for (var i = 1; i < args.Length; i++)
        {
            var opt = args[i];
            string Value() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{opt} needs a value");
            usedOptions.Add(opt);
            switch (opt)
            {
                case "--definition": definition = Value(); break;
                case "--script": script = Value(); break;
                case "--recording": recording = Value(); break;
                case "--stubs": stubs = Value(); break;
                case "--against": against = Value(); break;
                case "--flows": flows = Value(); break;
                case "--enabled": enabled = Value(); break;
                case "--baseline": baseline = Value(); break;
                case "--newly-admitted":
                    var rawAdmitted = Value();
                    var parts = rawAdmitted.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Length == 0 || parts.Any(string.IsNullOrWhiteSpace))
                        throw new UsageException("--newly-admitted takes comma-separated <flow>@<semver> entries");
                    foreach (var entry in parts)
                    {
                        var at = entry.IndexOf('@');
                        if (at <= 0 || at == entry.Length - 1 || entry.IndexOf('@', at + 1) >= 0
                            || !FlowSemVer.TryParse(entry[(at + 1)..], out var parsedVer))
                            throw new UsageException($"--newly-admitted: '{entry}' must be <flow>@<semver>");
                        newlyAdmitted.Add($"{entry[..at]}@{parsedVer}");
                    }
                    break;
                case "--format": format = Value(); break;
                case "--flows-commit": flowsCommit = Value(); break;
                case "--out": outDir = Value(); break;
                case "--parallel":
                    if (!int.TryParse(Value(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var many) || many is < 1 or > 64)
                        throw new UsageException("--parallel takes a whole number from 1 to 64");
                    parallel = many;
                    break;
                case "--title": title = Value(); break;
                case "--label": labels.Add(Value()); break;
                case "--protocol": protocol = Value(); break;
                case "--store": store = Value(); break;
                case "--capability": capabilities.Add(Value()); break;
                case "--input":
                    var pair = Value().Split('=', 2);
                    if (pair.Length != 2 || !inputs.TryAdd(pair[0], pair[1])) throw new UsageException("--input takes name=value, each name once");
                    break;
                case "--views": views = true; break;
                case "--step": step = true; break;
                case "--break":
                    breaks.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--engine":
                    var text = Value();
                    if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1)
                        throw new UsageException("--engine takes a whole number of at least 1");
                    if (n > BrainEngine.ApiVersion)
                        throw new UsageException($"--engine {n}: this runner implements engine {BrainEngine.ApiVersion}; build a newer runner to target {n}");
                    engine = n;
                    break;
                default:
                    throw new UsageException($"unknown option '{args[i]}'");
            }
        }

        if (command == "batch")
        {
            if (string.IsNullOrWhiteSpace(outDir)) throw new UsageException("batch needs --out <dir>");
            for (var i = 1; i < args.Length; i += 2)
                if (args[i] is not ("--out" or "--parallel")) throw new UsageException($"{args[i]} goes into the args of a run, not of the batch");
        }
        else if (outDir is not null || parallel is not null) throw new UsageException("--out and --parallel go with batch");
        if (command == "delivers-changes")
        {
            if (flows is null) throw new UsageException("delivers-changes needs --flows <dir>: the runner has no flows of its own");
            if (usedOptions.FirstOrDefault(o => o is not ("--flows" or "--enabled" or "--baseline" or "--newly-admitted" or "--format" or "--flows-commit")) is { } disallowed)
                throw new UsageException($"{disallowed} does not go with delivers-changes");
            if (baseline is not null && enabled is null)
                throw new UsageException("--baseline requires --enabled");
            if (format is not null && format is not ("json" or "markdown"))
                throw new UsageException("--format takes json or markdown");
        }
        else if (enabled is not null)
        {
            throw new UsageException("--enabled goes with delivers-changes");
        }
        else if (baseline is not null || newlyAdmitted.Count > 0)
        {
            throw new UsageException("--baseline and --newly-admitted go with delivers-changes");
        }
        else if (format is not null || flowsCommit is not null)
        {
            throw new UsageException("--format and --flows-commit go with delivers-changes");
        }
        if (command is not ("manifest" or "delivers-changes" or "batch") && definition is null) throw new UsageException($"{command} needs --definition <file>: the runner has no flows of its own");
        if (command == "manifest" && flows is null) throw new UsageException("manifest needs --flows <dir>: the runner has no flows of its own");
        if (command == "sandbox" && script is null) throw new UsageException("sandbox needs --script <replies.json>");
        if (command == "replay" && recording is null) throw new UsageException("replay needs --recording <run.jsonl>");
        if (command == "replay" && (step || breaks.Count > 0)) throw new UsageException("replay runs without breakpoints");
        if (stubs is not null && command != "dry-run") throw new UsageException("--stubs goes with dry-run; a sandbox script or a recording has its own replies");
        if (capabilities.Count > 0 && command != "dry-run") throw new UsageException("--capability goes with dry-run; a sandbox script or a recording has its own start");
        if (inputs.Count > 0 && command != "dry-run") throw new UsageException("--input goes with dry-run; a sandbox script or a recording has its own start");
        if (views && command != "dry-run") throw new UsageException("--views goes with dry-run");
        if (store is not null && store != "memory")
            throw new UsageException($"--store {store}: only 'memory' is available (no database, no Docker)");
        if (protocol is not null && protocol is not ("v1" or "v2" or "v3"))
            throw new UsageException("--protocol takes v1, v2 or v3");

        return new Options
        {
            Command = command,
            Definition = definition,
            Script = script,
            Recording = recording,
            Stubs = stubs,
            Against = against,
            FlowsDir = flows,
            EnabledPath = enabled,
            BaselineDir = baseline,
            NewlyAdmitted = newlyAdmitted,
            Format = format ?? "json",
            FlowsCommit = flowsCommit,
            OutDir = outDir,
            Parallel = parallel ?? Environment.ProcessorCount,
            Engine = engine,
            Breakpoints = breaks,
            Step = step,
            Title = title ?? StartSpec.Default.Title,
            Labels = labels,
            Capabilities = capabilities,
            Inputs = inputs.Count > 0 ? inputs : null,
            Views = views,
            Protocol = protocol ?? StartSpec.Default.ProtocolVersion,
        };
    }
}
