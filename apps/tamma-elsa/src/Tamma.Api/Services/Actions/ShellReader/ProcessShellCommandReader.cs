using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// Runs the pinned <c>tamma-shell-reader serve</c> as one long-lived process and asks it to
/// read each shell command (protocol <c>tamma-shell-reader/1</c>: one JSON object per line on
/// stdin and stdout, answered in order). Before every start the binary's SHA-256 must match the
/// lock. The process gets no environment beyond <c>PATH</c> and <c>LANG</c>, so no secret of the
/// API reaches it.
///
/// <para>Fail closed, never throw: a missing or changed binary, a start that fails or gives no
/// ready line, a reading over the budget (queueing included), a crash, or an answer that is not
/// the contract's is <see cref="ShellReading.Failed"/> (<c>shell.opaque</c> at 101). A reading
/// that times out or is malformed kills the process, since a late answer would answer the next
/// request; the next reading starts a new one. After a failed start, starts are not retried for
/// <see cref="RestartBackoff"/>, so a broken binary fails each call at once instead of slowly.</para>
/// </summary>
public sealed class ProcessShellCommandReader : IShellCommandReader, IDisposable
{
    /// <summary>The longest command sent; a longer one is <c>shell.oversize</c> (Desktop's limit).</summary>
    public const int MaxCommandBytes = 256 * 1024;

    /// <summary>
    /// The longest request line the reader takes (262144 bytes, the whole JSON line). A request
    /// whose line would be longer is never sent: a read is <c>shell.oversize</c>, a judge request
    /// <c>too_large</c>.
    /// </summary>
    public const int MaxLineBytes = 256 * 1024;

    /// <summary>Room left in a line for the <c>id</c> the exchange adds (<c>,"id":"</c>, up to 20 digits, <c>"</c>).</summary>
    private const int IdRoomBytes = 32;

    /// <summary>The reader's protocol-1 <c>to_person</c> codes.</summary>
    public static readonly IReadOnlySet<string> ToPersonCodes =
        new HashSet<string>(StringComparer.Ordinal) { "not_unclear", "too_large", "withheld", "unseeable_value" };

    private static readonly System.Text.RegularExpressions.Regex SemVer =
        new(@"^[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.+-]*)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public const int MaxParts = 256;

    private const int MaxAnswerChars = 1024 * 1024;

    /// <summary>The longest model reply sent to the reader; a longer one is <c>unreadable</c>.</summary>
    public const int MaxReplyBytes = 64 * 1024;

    /// <summary>The longest judge prompt taken from the reader.</summary>
    public const int MaxPromptChars = 128 * 1024;

    /// <summary>The most actions one judged reply may name.</summary>
    public const int MaxJudgedActions = 1024;
    private const int MaxStderrLines = 50;

    internal static readonly TimeSpan RestartBackoff = TimeSpan.FromSeconds(30);

    /// <summary>Less budget than this left after the wait: <c>busy</c>, sent to nobody.</summary>
    private const double MinSendMs = 5;

    private readonly ShellReaderLock _lock;
    private readonly ShellReaderOptions _options;
    private readonly ILogger<ProcessShellCommandReader> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _turn = new(1, 1);

    private Process? _process;
    private volatile bool _disposed;
    private Process? _starting;
    private long _nextId;
    private DateTimeOffset _noStartBefore = DateTimeOffset.MinValue;
    private string _lastStartFailure = "not_started";

    public ProcessShellCommandReader(
        ShellReaderLock pin, IOptions<ShellReaderOptions> options, ILogger<ProcessShellCommandReader> logger, TimeProvider? time = null)
    {
        _lock = pin ?? throw new ArgumentNullException(nameof(pin));
        _options = options?.Value ?? new ShellReaderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    public bool IsConfigured => _lock.IsPinned;

    /// <summary>The version the running reader gave in its ready line (null when none runs).</summary>
    public string? RunningVersion { get; private set; }

    public Task<ShellReading> ReadAsync(string command, ShellReadContext context, int? dial = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        context ??= ShellReadContext.None;
        if (!IsConfigured) return Task.FromResult(ShellReading.Failed("not_configured"));
        // A dial the reader does not take (0 to 100) is never sent: the call is a person's.
        if (dial is { } bad && !IsDial(bad)) return Task.FromResult(ShellReading.Failed("bad_dial"));
        var oversize = new ShellReading("shell.oversize", ShellReading.AlwaysAsk, Array.Empty<ShellReadPart>(), "always_ask", null);
        if (Encoding.UTF8.GetByteCount(command) > MaxCommandBytes) return Task.FromResult(oversize);
        var request = new JsonObject
        {
            ["op"] = "read",
            ["tool"] = "Bash",
            ["command"] = command,
            ["context"] = ContextJson(context),
        };
        if (dial is { } d) request["dial"] = d;
        if (LineTooLarge(request)) return Task.FromResult(oversize);
        return ExchangeAsync(request, _options.BudgetMs,
            (line, id) => (ParseAnswer(line, id, out var e), e), Fail, ct);
    }

    /// <summary>
    /// #587: the prompt Desktop's judge gives the Orchestrator's model for an unclear command at
    /// this dial, or the reason the call goes to a person with no model call (an unseeable value,
    /// an input too large, a secret in it, …).
    /// </summary>
    public Task<ShellJudgePrompt> JudgePromptAsync(string command, ShellReadContext context, int dial, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!IsConfigured) return Task.FromResult(ShellJudgePrompt.ToAPerson("not_configured"));
        if (!IsDial(dial)) return Task.FromResult(ShellJudgePrompt.ToAPerson("bad_dial"));
        if (Encoding.UTF8.GetByteCount(command) > MaxCommandBytes) return Task.FromResult(ShellJudgePrompt.ToAPerson("too_large"));
        var request = new JsonObject
        {
            ["op"] = "judge_prompt",
            ["tool"] = "Bash",
            ["command"] = command,
            ["context"] = ContextJson(context ?? ShellReadContext.None),
            ["dial"] = dial,
        };
        if (LineTooLarge(request)) return Task.FromResult(ShellJudgePrompt.ToAPerson("too_large"));
        return ExchangeAsync(request, _options.JudgeBudgetMs,
            (line, id) => (ParseJudgePrompt(line, id, out var e), e), code => ShellJudgePrompt.ToAPerson(ReaderCode(code)), ct);
    }

    /// <summary>
    /// #587: the engine's decision on the model's reply. Desktop's code checks the reply's
    /// action list against the command and grades each named action, path and host by its level.
    /// </summary>
    public Task<ShellJudgeVerdict> JudgeReplyAsync(string command, ShellReadContext context, int dial, string reply, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(reply);
        if (!IsConfigured) return Task.FromResult(ShellJudgeVerdict.NotJudged("not_configured"));
        if (!IsDial(dial)) return Task.FromResult(ShellJudgeVerdict.NotJudged("bad_dial"));
        if (Encoding.UTF8.GetByteCount(command) > MaxCommandBytes) return Task.FromResult(ShellJudgeVerdict.NotJudged("too_large"));
        if (Encoding.UTF8.GetByteCount(reply) > MaxReplyBytes) return Task.FromResult(ShellJudgeVerdict.NotJudged("unreadable"));
        var request = new JsonObject
        {
            ["op"] = "judge_reply",
            ["tool"] = "Bash",
            ["command"] = command,
            ["context"] = ContextJson(context ?? ShellReadContext.None),
            ["dial"] = dial,
            ["reply"] = reply,
        };
        if (LineTooLarge(request)) return Task.FromResult(ShellJudgeVerdict.NotJudged("too_large"));
        return ExchangeAsync(request, _options.JudgeBudgetMs,
            (line, id) => (ParseJudgeReply(line, id, out var e), e), code => ShellJudgeVerdict.NotJudged(ReaderCode(code)), ct);
    }

    /// <summary>
    /// One request and its answer, under the turn lock, within <paramref name="budgetMs"/>
    /// (queueing included; a start has its own budget). Every failure is <paramref name="fail"/>'s
    /// answer for its code. A slow or malformed answer stops the process, since its late answer
    /// would answer the next request.
    /// </summary>
    private async Task<T> ExchangeAsync<T>(
        JsonObject request, int budgetMs, Func<string, string, (T? Value, string? ReaderError)> parse, Func<string, T> fail, CancellationToken ct)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        using (var queue = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            queue.CancelAfter(budgetMs);
            try
            {
                await _turn.WaitAsync(queue.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return fail(LogFailure("busy"));
            }
        }

        try
        {
            if (_process is null)
            {
                var startFailure = await StartAsync(ct).ConfigureAwait(false);
                if (startFailure is not null) return fail(LogFailure(startFailure));
                watch.Restart(); // a start has its own budget; the request then gets a whole one
            }

            // A wait that used up the budget is busy: nothing is sent, so the process stays.
            var remainingMs = budgetMs - watch.Elapsed.TotalMilliseconds;
            if (remainingMs < MinSendMs) return fail(LogFailure("busy"));
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));

            var process = _process!;
            var id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
            request["id"] = id;

            string? line;
            try
            {
                await process.StandardInput.WriteLineAsync(request.ToJsonString().AsMemory(), budget.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(budget.Token).ConfigureAwait(false);
                line = await process.StandardOutput.ReadLineAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Stop();
                return fail(LogFailure("timeout"));
            }
            catch (OperationCanceledException)
            {
                Stop(); // the answer may still come, and would answer the next request
                throw;
            }
            catch (IOException)
            {
                Stop();
                return fail(LogFailure("exited"));
            }

            if (line is null)
            {
                Stop();
                return fail(LogFailure("exited"));
            }

            var (answer, readerError) = parse(line, id);
            if (answer is not null) return answer;
            if (readerError is not null)
            {
                _logger.LogError("The shell reader refused a request ({Code}); the call goes to a person.", readerError);
                return fail("reader_error");
            }
            Stop();
            return fail(LogFailure("bad_answer"));
        }
        finally
        {
            _turn.Release();
        }
    }

    private static bool IsDial(int dial) => dial is >= 0 and <= 100;

    /// <summary>Whether the request's line, with the id the exchange adds, is past the reader's 262144 bytes.</summary>
    private static bool LineTooLarge(JsonObject request) =>
        Encoding.UTF8.GetByteCount(request.ToJsonString()) + IdRoomBytes > MaxLineBytes;

    /// <summary>A judge failure's code: <c>reader_</c> and the exchange's code, prefixed once.</summary>
    internal static string ReaderCode(string code) => code.StartsWith("reader_", StringComparison.Ordinal) ? code : "reader_" + code;

    private string LogFailure(string code)
    {
        _logger.LogError("The shell reader gave no answer ({Code}); the call goes to a person.", code);
        return code;
    }

    private static ShellReading Fail(string code) => ShellReading.Failed(code);

    private static JsonObject ContextJson(ShellReadContext c)
    {
        var o = new JsonObject();
        if (c.Cwd is not null) o["cwd"] = c.Cwd;
        if (c.RunRoot is not null) o["run_root"] = c.RunRoot;
        if (c.ScratchRoot is not null) o["scratch_root"] = c.ScratchRoot;
        if (c.HomeDir is not null) o["home_dir"] = c.HomeDir;
        return o;
    }

    /// <summary>
    /// Start the process and read its ready line. Returns null when it runs, else the failure's
    /// code. Called under the turn lock.
    /// </summary>
    private async Task<string?> StartAsync(CancellationToken ct)
    {
        if (_disposed) return "disposed";
        if (_time.GetUtcNow() < _noStartBefore) return _lastStartFailure;
        var failure = await TryStartAsync(ct).ConfigureAwait(false);
        if (failure is not null)
        {
            _lastStartFailure = failure;
            _noStartBefore = _time.GetUtcNow() + RestartBackoff;
        }
        return failure;
    }

    private async Task<string?> TryStartAsync(CancellationToken ct)
    {
        var path = _options.Path;
        if (!File.Exists(path)) return "missing";
        if (_lock.Protocol != 1 || _lock.BinarySha256 is null) return "lock_incomplete";
        string actual;
        try
        {
            await using var file = File.OpenRead(path);
            actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)).ToLowerInvariant();
        }
        catch (IOException) { return "missing"; }
        catch (UnauthorizedAccessException) { return "missing"; }
        if (!string.Equals(actual, _lock.BinarySha256, StringComparison.Ordinal)) return "hash_mismatch";

        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        info.ArgumentList.Add("serve");
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        info.Environment["LANG"] = "C.UTF-8";

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("no process");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            _logger.LogError(ex, "The shell reader could not be started.");
            return "start_failed";
        }
        _ = DrainStderrAsync(process);

        // The process is kept only once its ready line is right; any other end kills it.
        var kept = false;
        Volatile.Write(ref _starting, process);
        if (_disposed) Kill(process);
        try
        {
            using var startBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startBudget.CancelAfter(_options.StartBudgetMs);
            string? ready;
            try
            {
                ready = await process.StandardOutput.ReadLineAsync(startBudget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "start_timeout"; }
            catch (IOException) { return "bad_start"; }

            if (ready is null || ready.Length > 4096) return "bad_start";
            string? version;
            try
            {
                if (JsonNode.Parse(ready) is not JsonObject o
                    || o["ready"] is not JsonValue r || !r.TryGetValue<bool>(out var isReady) || !isReady
                    || o["protocol"] is not JsonValue p || !p.TryGetValue<int>(out var protocol) || protocol != 1)
                    return "bad_start";
                // The reader's version is required, as semver (build metadata included).
                if (o["reader"] is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length > 64 || !SemVer.IsMatch(s))
                    return "bad_start";
                version = s;
            }
            catch (JsonException) { return "bad_start"; }

            if (_disposed) return "disposed";
            _process = process;
            RunningVersion = version;
            kept = true;
            _logger.LogInformation("The shell reader {Version} started (pinned {Pinned}).", RunningVersion, _lock.Version);
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _starting, null, process);
            if (!kept) Kill(process);
        }
    }

    private async Task DrainStderrAsync(Process process)
    {
        try
        {
            var lines = 0;
            string? line;
            while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (++lines > MaxStderrLines) continue;
                _logger.LogWarning("shell reader: {Line}", line.Length > 500 ? line[..500] : line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The process was stopped.
        }
    }

    private void Stop()
    {
        var process = _process;
        _process = null;
        RunningVersion = null;
        if (process is not null) Kill(process);
    }

    private static void Kill(Process process)
    {
        KillOnly(process);
        process.Dispose();
    }

    /// <summary>
    /// The reading in one answer line, or null when the line is not the contract's answer to
    /// <paramref name="id"/>. A well-formed <c>error</c> answer sets <paramref name="readerError"/>
    /// (its code when it is a name, else <c>unnamed</c>).
    /// </summary>
    internal static ShellReading? ParseAnswer(string line, string id, out string? readerError)
    {
        if (ParseObject(line, id, out readerError) is not { } o) return null;

        if (!TryName(o["action_id"], out var actionId) || !TryLevel(o["level"], out var level)) return null;
        // read_failed: the reader could not read it, fail closed (unknown at 101, nothing else).
        if (!o.ContainsKey("parts") && !o.ContainsKey("routing_kind"))
            return actionId == "unknown" && level == ShellReading.AlwaysAsk
                ? new ShellReading(actionId, level, Array.Empty<ShellReadPart>(), null, null)
                : null;
        if (!o.ContainsKey("parts") || !o.ContainsKey("routing_kind")) return null;

        string? routing = null;
        if (o["routing_kind"] is JsonValue rk)
        {
            if (!rk.TryGetValue<string>(out var r) || !ShellReading.RoutingKinds.Contains(r)) return null;
            routing = r;
        }
        else if (o["routing_kind"] is not null) return null;

        var parts = new List<ShellReadPart>();
        if (o["parts"] is JsonArray array)
        {
            if (array.Count > MaxParts) return null;
            foreach (var item in array)
            {
                if (item is not JsonObject p) return null;
                if (p["command"] is not JsonValue cv || !cv.TryGetValue<string>(out var program) || !ShellReading.IsProgram(program)) return null;
                string? sub = null;
                if (p["subcommand"] is JsonValue sv)
                {
                    if (!sv.TryGetValue<string>(out var s) || !ShellReading.IsProgram(s)) return null;
                    sub = s;
                }
                else if (p["subcommand"] is not null) return null;
                if (!TryName(p["action_id"], out var partAction) || !TryLevel(p["level"], out var partLevel)) return null;
                string? cause = null;
                if (p["opaque_cause"] is JsonValue oc)
                {
                    if (!oc.TryGetValue<string>(out var c) || !ShellReading.OpaqueCauses.Contains(c)) return null;
                    cause = c;
                }
                else if (p["opaque_cause"] is not null) return null;
                parts.Add(new ShellReadPart(program, sub, partAction, partLevel,
                    OptionalName(p["reason"]), OptionalName(p["raised_by"]), cause));
            }
        }
        else if (o["parts"] is not null) return null;

        return new ShellReading(actionId, level, parts, routing, null);
    }

    /// <summary>A <c>judge_prompt</c> answer: <c>{id, prompt}</c> or <c>{id, to_person: code}</c>.</summary>
    internal static ShellJudgePrompt? ParseJudgePrompt(string line, string id, out string? readerError)
    {
        if (ParseObject(line, id, out readerError) is not { } o) return null;
        if (o.ContainsKey("to_person") == o.ContainsKey("prompt")) return null;
        if (o.ContainsKey("to_person"))
            return o["to_person"] is JsonValue tv && tv.TryGetValue<string>(out var why) && ToPersonCodes.Contains(why)
                ? ShellJudgePrompt.ToAPerson(why)
                : null;
        return o["prompt"] is JsonValue pv && pv.TryGetValue<string>(out var prompt) && prompt.Length is > 0 and <= MaxPromptChars
            ? new ShellJudgePrompt(prompt, null)
            : null;
    }

    /// <summary>A <c>judge_reply</c> answer: <c>{id, outcome, action_id?, level, actions: [{part, action_id, level}]}</c>.</summary>
    internal static ShellJudgeVerdict? ParseJudgeReply(string line, string id, out string? readerError)
    {
        if (ParseObject(line, id, out readerError) is not { } o) return null;
        if (o["outcome"] is not JsonValue ov || !ov.TryGetValue<string>(out var outcome) || !ShellJudgeVerdict.Outcomes.Contains(outcome)) return null;
        if (!TryLevel(o["level"], out var level)) return null;
        string? actionId = null;
        if (o["action_id"] is not null)
        {
            if (!TryName(o["action_id"], out var a)) return null;
            actionId = a;
        }
        var actions = new List<ShellJudgedAction>();
        if (o["actions"] is JsonArray array)
        {
            if (array.Count > MaxJudgedActions) return null;
            foreach (var item in array)
            {
                if (item is not JsonObject x
                    || x["part"] is not JsonValue pv || !pv.TryGetValue<int>(out var part) || part < 1
                    || !TryName(x["action_id"], out var action) || !TryLevel(x["level"], out var actionLevel))
                    return null;
                actions.Add(new ShellJudgedAction(part, action, actionLevel));
            }
        }
        else return null; // actions is required on every reply answer
        // "allowed" must name what it allowed, its deciding action, and a level a dial reaches.
        if (outcome == ShellJudgeVerdict.Allowed
            && (actions.Count == 0 || actionId is null || level > 100 || actions.Any(x => x.Level > level))) return null;
        return new ShellJudgeVerdict(outcome, actionId, level, actions);
    }

    /// <summary>The answer object for <paramref name="id"/>, or null (with <paramref name="readerError"/> for an error answer).</summary>
    private static JsonObject? ParseObject(string line, string id, out string? readerError)
    {
        readerError = null;
        if (line.Length > MaxAnswerChars) return null;
        JsonObject o;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject parsed) return null;
            o = parsed;
        }
        catch (JsonException) { return null; }
        if (o["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var gotId)) return null;
        // An error whose request id the reader could not read (a line too large) has an empty id.
        if (gotId != id && !(gotId.Length == 0 && o["error"] is JsonValue)) return null;
        if (o["error"] is JsonValue ev)
        {
            readerError = ev.TryGetValue<string>(out var code) && ShellReading.IsName(code, 64) ? code : "unnamed";
            return null;
        }
        if (o["error"] is not null) return null;
        return o;
    }

    private static bool TryName(JsonNode? node, out string name)
    {
        name = string.Empty;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s) || !ShellReading.IsName(s)) return false;
        name = s;
        return true;
    }

    private static bool TryLevel(JsonNode? node, out int level)
    {
        level = 0;
        return node is JsonValue v && v.TryGetValue<int>(out level) && level is >= 0 and <= ShellReading.AlwaysAsk;
    }

    /// <summary>A free reason or "raised by" is kept only when it is a plain name (it may hold text otherwise).</summary>
    private static string? OptionalName(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && ShellReading.IsName(s) ? s : null;

    /// <summary>
    /// Stops the reader. A start still under way kills its own process when it sees this. The
    /// turn lock is not disposed, so a request still running can release it.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        if (Interlocked.Exchange(ref _starting, null) is { } starting) KillOnly(starting);
        Stop();
    }

    /// <summary>Kill without disposing: the start that owns the process disposes it.</summary>
    private static void KillOnly(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }
}
