using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tamma.FlowRunner;

/// <summary>
/// <c>batch</c>: many dry runs in one process, so .NET and Elsa warm up once. Each run has its own
/// host, events file and errors, exactly as if it had been started on its own.
/// </summary>
public static partial class Batch
{
    private const int StderrTail = 2048;

    /// <summary>One line of the input: <c>{"id": "…", "args": ["dry-run", …]}</c>.</summary>
    private sealed record Item(string Id, string[] Args);

    /// <summary>
    /// Runs every line of <paramref name="stdin"/>, writes <c>&lt;out&gt;/&lt;id&gt;.jsonl</c> per run and one result line
    /// as it ends. Bad input starts nothing. The exit code says whether the batch ran, not how its runs ended.
    /// </summary>
    public static async Task<int> RunAsync(string outDir, int parallel, TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        IReadOnlyList<Item> items;
        try
        {
            items = Read(await stdin.ReadToEndAsync(ct).ConfigureAwait(false));
            Directory.CreateDirectory(outDir);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"cannot run the batch: {e.Message}").ConfigureAwait(false);
            return Program.ExitUsage;
        }

        using var oneLine = new SemaphoreSlim(1);
        await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (item, token) =>
        {
            var (code, errors) = await RunOneAsync(item, Path.Combine(outDir, item.Id + ".jsonl"), token).ConfigureAwait(false);
            var line = new JsonObject
            {
                ["id"] = item.Id,
                ["exit"] = code,
                ["stderr"] = errors.Length > StderrTail ? errors[^StderrTail..] : errors,
            }.ToJsonString();
            await oneLine.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await stdout.WriteLineAsync(line).ConfigureAwait(false);
                await stdout.FlushAsync(token).ConfigureAwait(false);
            }
            finally
            {
                oneLine.Release();
            }
        }).ConfigureAwait(false);
        return Program.ExitOk;
    }

    private static async Task<(int Code, string Errors)> RunOneAsync(Item item, string file, CancellationToken ct)
    {
        var errors = new StringWriter();
        try
        {
            // Never over a file, or through a link, that is already there.
            await using var events = new StreamWriter(new FileStream(file, FileMode.CreateNew));
            var code = await Program.RunAsync(item.Args, TextReader.Null, events, errors, ct).ConfigureAwait(false);
            return (code, errors.ToString());
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // One broken run is that run's failure; the others carry on.
            await errors.WriteLineAsync($"{e.GetType().Name}: {e.Message}").ConfigureAwait(false);
            return (Program.ExitFailed, errors.ToString());
        }
    }

    private static List<Item> Read(string input)
    {
        var items = new List<Item>();
        // An id names a file, and some disks do not tell upper from lower case.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var line in input.Split('\n'))
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            string? id;
            string[]? args;
            try
            {
                var item = JsonNode.Parse(line)!.AsObject();
                id = item["id"]?.GetValue<string>();
                args = item["args"]?.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
            {
                throw new FormatException($"line {number} is not {{\"id\": \"…\", \"args\": [\"…\"]}}");
            }
            if (id is null || !IdPattern().IsMatch(id))
                throw new FormatException($"line {number}: id must be letters, digits, '.', '_', '-' or '@', start with a letter or digit, and be at most 200 long");
            if (!ids.Add(id)) throw new FormatException($"line {number}: id '{id}' is used twice");
            if (args is not ["dry-run", ..]) throw new FormatException($"line {number}: a batch runs only dry-run");
            if (Pauses(args)) throw new FormatException($"line {number}: a batch runs without breakpoints");
            items.Add(new Item(id, args));
        }
        return items;
    }

    /// <summary>Nobody can answer a pause here. Arguments that do not parse fail as that run, with its own message.</summary>
    private static bool Pauses(string[] args)
    {
        try
        {
            var options = Options.Parse(args);
            return options.Step || options.Breakpoints.Count > 0;
        }
        catch (UsageException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._@-]{0,199}\z")]
    private static partial Regex IdPattern();
}
