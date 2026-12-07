using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// The process client for Desktop's shell reader (protocol tamma-shell-reader/1), against a fake
/// reader script: it reads, sends where the call runs, and fails closed (shell.opaque at 101) on
/// a changed or missing binary, a bad start, a slow or malformed answer, and a crash. The reader
/// never sees the API's environment.
/// </summary>
[TestFixture]
[Platform(Exclude = "Win")]
public sealed class ProcessShellCommandReaderTests
{
    private string _dir = null!;
    private string _log = null!;

    private const string Ready = """echo '{"ready":true,"protocol":1,"reader":"1.0.0"}'""";

    /// <summary>Answers every read with fs.read.outside (90) and one part; slow on "slow"; error on "refuse".</summary>
    private string Answering => $$"""
        echo start >> "{{_log}}"
        {{Ready}}
        while IFS= read -r line; do
          printf '%s\n' "$line" >> "{{_log}}"
          id=$(printf '%s' "$line" | sed -E 's/.*"id":"([0-9]+)".*/\1/')
          case "$line" in
            *'"op":"judge_prompt"'*'"command":"unseeable"'*) echo "{\"id\":\"$id\",\"to_person\":\"unseeable_value\"}"; continue ;;
            *'"op":"judge_prompt"'*'"command":"refuse"'*) echo "{\"id\":\"$id\",\"error\":\"bad_request\"}"; continue ;;
            *'"op":"judge_prompt"'*) echo "{\"id\":\"$id\",\"prompt\":\"Map the tool call.\"}"; continue ;;
            *'"op":"judge_reply"'*'"reply":"bad"'*) echo "{\"id\":\"$id\",\"outcome\":\"allowed\",\"level\":30,\"actions\":[]}"; continue ;;
            *'"op":"judge_reply"'*) echo "{\"id\":\"$id\",\"outcome\":\"allowed\",\"action_id\":\"fs.read\",\"level\":30,\"actions\":[{\"part\":1,\"action_id\":\"fs.read\",\"level\":30}]}"; continue ;;
            *'"command":"slow"'*) sleep 5 ;;
            *'"command":"refuse"'*) echo "{\"id\":\"$id\",\"error\":\"bad_request\"}"; continue ;;
            *'"command":"garbage"'*) echo "not json"; continue ;;
          esac
          act=fs.read.outside
          if [ -n "$TAMMA_TEST_SECRET" ]; then act=env.leaked; fi
          echo "{\"id\":\"$id\",\"action_id\":\"$act\",\"level\":90,\"routing_kind\":null,\"parts\":[{\"command\":\"cat\",\"action_id\":\"$act\",\"level\":90,\"reason\":\"map\",\"opaque_cause\":null}]}"
        done
        """;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tamma-shell-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _log = Path.Combine(_dir, "log.txt");
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("TAMMA_TEST_SECRET", null);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Script(string body)
    {
        var path = Path.Combine(_dir, "tamma-shell-reader");
        File.WriteAllText(path, "#!/bin/bash\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static ProcessShellCommandReader Reader(string path, int budgetMs = 3000, string? sha = null) =>
        new(new ShellReaderLock(1, "1.0.0", sha ?? (File.Exists(path) ? Sha(path) : new string('a', 64))),
            Options.Create(new ShellReaderOptions { Path = path, BudgetMs = budgetMs, StartBudgetMs = 5000 }),
            NullLogger<ProcessShellCommandReader>.Instance);

    private int Starts() => File.Exists(_log) ? File.ReadAllLines(_log).Count(l => l == "start") : 0;

    private static readonly ShellReadContext Run = new("/home/runner/work/app/app/src", "/home/runner/work/app/app", "/home/runner/work/_temp", "/home/runner");

    [Test]
    public async Task ItReadsTheCommand_WithWhereItRuns()
    {
        using var reader = Reader(Script(Answering));

        var reading = await reader.ReadAsync("cat ~/.netrc", Run);

        reading.IsFailed.Should().BeFalse(reading.Failure);
        reading.ActionId.Should().Be("fs.read.outside");
        reading.Level.Should().Be(90);
        reading.Parts.Should().ContainSingle().Which.Should().Be(new ShellReadPart("cat", null, "fs.read.outside", 90, "map", null, null));
        var sent = JsonNode.Parse(File.ReadAllLines(_log).Single(l => l.StartsWith('{')))!.AsObject();
        sent["op"]!.GetValue<string>().Should().Be("read");
        sent["tool"]!.GetValue<string>().Should().Be("Bash");
        sent["command"]!.GetValue<string>().Should().Be("cat ~/.netrc");
        sent["context"]!.ToJsonString().Should().Be("""{"cwd":"/home/runner/work/app/app/src","run_root":"/home/runner/work/app/app","scratch_root":"/home/runner/work/_temp","home_dir":"/home/runner"}""");
        reader.RunningVersion.Should().Be("1.0.0");
    }

    [TestCase(-1)]
    [TestCase(101)]
    public async Task ADialOutsideZeroTo100_IsNeverSent_AndTheCallIsAPersons(int dial)
    {
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("ls", Run, dial)).Failure.Should().Be("bad_dial");
        (await reader.JudgePromptAsync("eval x", Run, dial)).ToPerson.Should().Be("bad_dial");
        (await reader.JudgeReplyAsync("eval x", Run, dial, "r")).Outcome.Should().Be("bad_dial");
        Starts().Should().Be(0, "nothing was sent");
    }

    [TestCase(0)]
    [TestCase(100)]
    public async Task TheDialsEnds_AreSentAsTheyAre(int dial)
    {
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("ls", Run, dial)).IsFailed.Should().BeFalse();

        var sent = File.ReadAllLines(_log).Where(l => l.StartsWith('{')).Select(l => JsonNode.Parse(l)!.AsObject()).Single();
        sent["dial"]!.GetValue<int>().Should().Be(dial);
    }

    [Test]
    public async Task ALineThatWouldPassTheReadersLimit_IsNeverSent()
    {
        using var reader = Reader(Script(Answering));
        // Under the command limit, but each quote and newline doubles once written as JSON.
        var command = new string('"', ProcessShellCommandReader.MaxCommandBytes / 2 + 16);

        var reading = await reader.ReadAsync(command, Run, 70);

        reading.Should().BeEquivalentTo(new { ActionId = "shell.oversize", Level = ShellReading.AlwaysAsk, Failure = (string?)null });
        (await reader.JudgePromptAsync(command, Run, 70)).ToPerson.Should().Be("too_large");
        (await reader.JudgeReplyAsync("eval x", Run, 70, new string('"', ProcessShellCommandReader.MaxReplyBytes - 1) + new string('a', 0)))
            .Outcome.Should().NotBe("reader_bad_answer");
        (await reader.JudgeReplyAsync(new string('"', 100_000), Run, 70, new string('"', 60_000))).Outcome.Should().Be("too_large");
        Starts().Should().BeLessThan(2, "no line past the limit was sent, so the reader never restarted");
    }

    [TestCase("""{"ready":true,"protocol":1}""", "no version")]
    [TestCase("""{"ready":true,"protocol":1,"reader":"one"}""", "a version that is not semver")]
    public async Task AReadyLineWithoutASemverVersion_IsABadStart(string ready, string what)
    {
        using var reader = Reader(Script($"echo '{ready}'; while read -r line; do :; done"));

        (await reader.ReadAsync("ls", Run)).Failure.Should().Be("bad_start", what);
    }

    [Test]
    public async Task AVersionWithBuildMetadata_IsKept()
    {
        using var reader = Reader(Script($$"""
            echo '{"ready":true,"protocol":1,"reader":"1.2.3+git.abc"}'
            while IFS= read -r line; do
              id=$(printf '%s' "$line" | sed -E 's/.*"id":"([0-9]+)".*/\1/')
              echo "{\"id\":\"$id\",\"action_id\":\"fs.read\",\"level\":1,\"parts\":[],\"routing_kind\":null}"
            done
            """));

        (await reader.ReadAsync("ls", Run)).IsFailed.Should().BeFalse();
        reader.RunningVersion.Should().Be("1.2.3+git.abc");
    }

    [Test]
    public async Task TheTenantsDial_GoesWithTheRead_SoTheAskIsKindedAtIt()
    {
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("ls", Run, dial: 75)).IsFailed.Should().BeFalse();
        (await reader.ReadAsync("ls", Run)).IsFailed.Should().BeFalse();

        var sent = File.ReadAllLines(_log).Where(l => l.StartsWith('{')).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        sent[0]["dial"]!.GetValue<int>().Should().Be(75);
        sent[1].ContainsKey("dial").Should().BeFalse("with no dial the reader reads at its own 100");
    }

    [Test]
    public async Task TheJudgesPrompt_AndTheEnginesVerdict_ComeFromTheReader()
    {
        using var reader = Reader(Script(Answering));

        var prompt = await reader.JudgePromptAsync("eval \"cat a\"", Run, 70);
        var verdict = await reader.JudgeReplyAsync("eval \"cat a\"", Run, 70, """{"parts":[{"part":1,"actions":[{"action":"fs.read","paths":["a"]}]}]}""");

        prompt.Should().Be(new ShellJudgePrompt("Map the tool call.", null));
        verdict.Outcome.Should().Be("allowed");
        verdict.Actions.Should().Equal(new ShellJudgedAction(1, "fs.read", 30));
        var sent = File.ReadAllLines(_log).Where(l => l.StartsWith('{')).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        sent.Select(o => o["op"]!.GetValue<string>()).Should().Equal("judge_prompt", "judge_reply");
        sent.Should().OnlyContain(o => o["dial"]!.GetValue<int>() == 70 && o["command"]!.GetValue<string>() == "eval \"cat a\"");
        sent[1]["reply"]!.GetValue<string>().Should().Contain("\"paths\":[\"a\"]");
        Starts().Should().Be(1, "one process answers reads and judge requests");
    }

    [Test]
    public async Task TheReaderCanSendTheCallToAPerson_WithNoModelCall()
    {
        using var reader = Reader(Script(Answering));

        (await reader.JudgePromptAsync("unseeable", Run, 70)).Should().Be(ShellJudgePrompt.ToAPerson("unseeable_value"));
    }

    [Test]
    public async Task AnAllowThatNamesNothing_IsNotTheContract_AndStopsTheReader()
    {
        using var reader = Reader(Script(Answering));

        var verdict = await reader.JudgeReplyAsync("eval x", Run, 70, "bad");

        verdict.Outcome.Should().Be("reader_bad_answer");
        verdict.Level.Should().Be(ShellReading.AlwaysAsk);
        (await reader.ReadAsync("ls", Run)).IsFailed.Should().BeFalse();
        Starts().Should().Be(2, "a malformed answer stops the process; the next request starts a new one");
    }

    [TestCase("""{"id":"1","outcome":"verdict_allow","level":30,"actions":[]}""")]
    [TestCase("""{"id":"1","outcome":"allowed","level":30,"actions":[{"part":1,"action_id":"fs.write","level":80}]}""")]
    [TestCase("""{"id":"1","outcome":"allowed","level":30,"actions":[{"part":0,"action_id":"fs.read","level":30}]}""")]
    [TestCase("""{"id":"1","outcome":"escalated","level":102,"actions":[]}""")]
    [TestCase("""{"id":"2","outcome":"escalated","level":90,"actions":[]}""")]
    [TestCase("""{"id":"1","outcome":"allowed","level":30,"actions":[{"part":1,"action_id":"fs.read","level":30}]}""")] // no deciding action
    [TestCase("""{"id":"1","outcome":"allowed","action_id":"shell.opaque","level":101,"actions":[{"part":1,"action_id":"shell.opaque","level":101}]}""")] // past every dial
    [TestCase("""{"id":"1","outcome":"escalated","level":90}""")] // actions is required
    [TestCase("""{"id":"1","outcome":"unreadable","level":101,"actions":null}""")]
    public void AJudgeReplyAnswerOutsideTheContract_IsRefused(string line) =>
        ProcessShellCommandReader.ParseJudgeReply(line, "1", out _).Should().BeNull();

    [TestCase("""{"id":"1","prompt":""}""")]
    [TestCase("""{"id":"1","prompt":"p","to_person":"withheld"}""")]
    [TestCase("""{"id":"1","to_person":"has a space"}""")]
    [TestCase("""{"id":"1"}""")]
    [TestCase("""{"id":"1","to_person":"unexpected_code"}""")] // not one of the four codes
    [TestCase("""{"id":"1","prompt":"p","to_person":null}""")]
    [TestCase("""{"id":"1","to_person":null}""")]
    public void AJudgePromptAnswerOutsideTheContract_IsRefused(string line) =>
        ProcessShellCommandReader.ParseJudgePrompt(line, "1", out _).Should().BeNull();

    [Test]
    public async Task WithNothingPinned_TheJudgeSendsTheCallToAPerson()
    {
        using var reader = new ProcessShellCommandReader(ShellReaderLock.Unpinned, Options.Create(new ShellReaderOptions()),
            NullLogger<ProcessShellCommandReader>.Instance);

        (await reader.JudgePromptAsync("eval x", Run, 70)).ToPerson.Should().Be("not_configured");
        (await reader.JudgeReplyAsync("eval x", Run, 70, "r")).Outcome.Should().Be("not_configured");
    }

    [Test]
    public async Task OneProcess_AnswersEveryReading()
    {
        using var reader = Reader(Script(Answering));

        for (var i = 0; i < 3; i++) (await reader.ReadAsync("ls", ShellReadContext.None)).IsFailed.Should().BeFalse();

        Starts().Should().Be(1);
    }

    [Test]
    public async Task TheApisEnvironment_NeverReachesTheReader()
    {
        Environment.SetEnvironmentVariable("TAMMA_TEST_SECRET", "sk-secret");
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("ls", ShellReadContext.None)).ActionId.Should().Be("fs.read.outside");
    }

    [Test]
    public async Task AChangedBinary_IsNeverStarted()
    {
        using var reader = Reader(Script(Answering), sha: new string('0', 64));

        var reading = await reader.ReadAsync("ls", ShellReadContext.None);

        reading.Should().Be(ShellReading.Failed("hash_mismatch"));
        reading.ActionId.Should().Be("shell.opaque");
        reading.Level.Should().Be(101);
        Starts().Should().Be(0);
    }

    [Test]
    public async Task AMissingBinary_FailsClosed()
    {
        using var reader = Reader(Path.Combine(_dir, "nope"));

        (await reader.ReadAsync("ls", ShellReadContext.None)).Failure.Should().Be("missing");
    }

    [Test]
    public async Task ABadStart_FailsClosed_AndIsNotRetriedAtOnce()
    {
        using var reader = Reader(Script($"""echo start >> "{_log}"; echo hello; sleep 5"""));

        (await reader.ReadAsync("ls", ShellReadContext.None)).Failure.Should().Be("bad_start");
        (await reader.ReadAsync("ls", ShellReadContext.None)).Failure.Should().Be("bad_start");

        Starts().Should().Be(1, "a failed start waits before the next try, so a broken reader fails each call at once");
    }

    [Test]
    public async Task ASlowReading_FailsClosed_AndTheNextReadingStartsAFreshReader()
    {
        using var reader = Reader(Script(Answering), budgetMs: 400);
        (await reader.ReadAsync("ls", ShellReadContext.None)).IsFailed.Should().BeFalse();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        (await reader.ReadAsync("slow", ShellReadContext.None)).Failure.Should().Be("timeout");
        watch.ElapsedMilliseconds.Should().BeLessThan(3000, "the budget ends the wait");

        (await reader.ReadAsync("ls", ShellReadContext.None)).IsFailed.Should().BeFalse("a late answer must not answer the next request");
        Starts().Should().Be(2);
    }

    [Test]
    public async Task AJudgeRequestTheReaderRefuses_IsReaderError_PrefixedOnce()
    {
        using var reader = Reader(Script(Answering));

        (await reader.JudgePromptAsync("refuse", ShellReadContext.None, 70)).ToPerson.Should().Be("reader_error");
        ProcessShellCommandReader.ReaderCode("timeout").Should().Be("reader_timeout");
    }

    [Test]
    public async Task ARefusal_FailsClosed_AndKeepsTheReader()
    {
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("refuse", ShellReadContext.None)).Failure.Should().Be("reader_error");
        (await reader.ReadAsync("ls", ShellReadContext.None)).IsFailed.Should().BeFalse();
        Starts().Should().Be(1);
    }

    [Test]
    public async Task AMalformedAnswer_FailsClosed_AndRestartsTheReader()
    {
        using var reader = Reader(Script(Answering));

        (await reader.ReadAsync("garbage", ShellReadContext.None)).Failure.Should().Be("bad_answer");
        (await reader.ReadAsync("ls", ShellReadContext.None)).IsFailed.Should().BeFalse();
        Starts().Should().Be(2);
    }

    [Test]
    public async Task AReaderThatExits_FailsClosed()
    {
        using var reader = Reader(Script($"""echo start >> "{_log}"; {Ready}; read -r line; exit 0"""));

        (await reader.ReadAsync("ls", ShellReadContext.None)).Failure.Should().Be("exited");
    }

    [Test]
    public async Task AnOversizeCommand_IsShellOversize_WithNoReader()
    {
        using var reader = Reader(Script(Answering));

        var reading = await reader.ReadAsync(new string('a', ProcessShellCommandReader.MaxCommandBytes + 1), ShellReadContext.None);

        reading.Should().BeEquivalentTo(new { ActionId = "shell.oversize", Level = 101, RoutingKind = "always_ask", Failure = (string?)null });
        Starts().Should().Be(0);
    }

    [Test]
    public async Task Unpinned_ReadsNothing()
    {
        using var reader = new ProcessShellCommandReader(ShellReaderLock.Unpinned, Options.Create(new ShellReaderOptions()),
            NullLogger<ProcessShellCommandReader>.Instance);

        reader.IsConfigured.Should().BeFalse();
        (await reader.ReadAsync("ls", ShellReadContext.None)).Failure.Should().Be("not_configured");
    }

    [TestCase("""{"id":"2","action_id":"fs.read","level":5}""", "another request's answer")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":102}""", "a level past 101")]
    [TestCase("""{"id":"1","action_id":"fs read","level":5}""", "an action that is not a name")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"routing_kind":"maybe"}""", "an unknown routing kind")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":[{"command":"cat","action_id":"fs.read","level":5,"opaque_cause":"vibes"}]}""", "an unknown cause")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":[{"command":"rm -rf","action_id":"fs.read","level":5}]}""", "a program with a space")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":{}}""", "parts that are not a list")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":[{"command":"git","subcommand":{"x":1},"action_id":"fs.read","level":5}]}""", "a subcommand that is not text")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":[{"command":"cat","action_id":"fs.read","level":5,"opaque_cause":7}]}""", "a cause that is not text")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"error":{"code":"x"}}""", "an error that is not a code")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5}""", "a read answer with no parts or routing kind that is not read_failed")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"parts":[]}""", "a read answer with no routing kind")]
    [TestCase("""{"id":"1","action_id":"fs.read","level":5,"routing_kind":null}""", "a read answer with no parts")]
    [TestCase("""{"id":"","action_id":"fs.read","level":5,"parts":[],"routing_kind":null}""", "an empty id on an answer that is not an error")]
    public void ParseAnswer_RefusesAnythingButTheContract(string line, string what)
    {
        ProcessShellCommandReader.ParseAnswer(line, "1", out var error).Should().BeNull(what);
        error.Should().BeNull();
    }

    [Test]
    public void ParseAnswer_DropsAFreeTextReason_AndKeepsTheReading()
    {
        var reading = ProcessShellCommandReader.ParseAnswer(
            """{"id":"1","action_id":"shell.opaque","level":101,"routing_kind":"unclear","parts":[{"command":"<unread>","action_id":"shell.opaque","level":101,"reason":"unread: a here doc with /home/x","opaque_cause":"unmodeled_shape"}]}""",
            "1", out _);

        reading!.RoutingKind.Should().Be("unclear");
        reading.Parts.Single().Should().Be(new ShellReadPart("<unread>", null, "shell.opaque", 101, null, null, "unmodeled_shape"));
    }

    [Test]
    public void ParseAnswer_ReadFailed_IsUnknownAt101()
    {
        var reading = ProcessShellCommandReader.ParseAnswer("""{"id":"1","action_id":"unknown","level":101}""", "1", out var error);

        error.Should().BeNull();
        reading.Should().BeEquivalentTo(new { ActionId = "unknown", Level = 101, Parts = Array.Empty<ShellReadPart>(), RoutingKind = (string?)null });
    }

    [Test]
    public void AToPersonCode_FromTheContract_IsKept()
    {
        foreach (var code in new[] { "not_unclear", "too_large", "withheld", "unseeable_value" })
            ProcessShellCommandReader.ParseJudgePrompt($$"""{"id":"1","to_person":"{{code}}"}""", "1", out _)!.ToPerson.Should().Be(code);
    }

    [Test]
    public void ATooLargeErrorWithTheEmptyId_IsAReaderError_NotABadAnswer()
    {
        // The reader never reads the id of a line past 262144 bytes, so its error's id is empty.
        ProcessShellCommandReader.ParseAnswer("""{"id":"","error":"too_large"}""", "7", out var error).Should().BeNull();
        error.Should().Be("too_large");
        ProcessShellCommandReader.ParseJudgePrompt("""{"id":"","error":"too_large"}""", "7", out error).Should().BeNull();
        error.Should().Be("too_large");
    }

    [Test]
    public void ParseAnswer_AnError_IsNamed()
    {
        ProcessShellCommandReader.ParseAnswer("""{"id":"1","error":"too_large"}""", "1", out var error).Should().BeNull();
        error.Should().Be("too_large");
        ProcessShellCommandReader.ParseAnswer("""{"id":"1","error":"a b c"}""", "1", out error).Should().BeNull();
        error.Should().Be("unnamed");
    }

    [Test]
    public void TheLock_PinsDesktopsReleasedReader()
    {
        using var stream = typeof(ShellReaderLock).Assembly.GetManifestResourceStream(ShellReaderLock.ResourceName)!;
        var text = new StreamReader(stream).ReadToEnd();

        // tamma-desktop v0.1.55, both hashes checked against the release's own .sha256 files.
        ShellReaderLock.Parse(text, "linux-x64").Should().Be(new ShellReaderLock(1, "0.1.55", "c143f6134cd5f5266e65f8e2bfa4180a6a9cae6fe88c4bad7fffef35dfce8bc6"));
        text.Should().Contain("linux-x64.url=https://github.com/Tam-ma/tamma-desktop/releases/download/v0.1.55/tamma-shell-reader-0.1.55-linux-x64.tar.gz\n")
            .And.Contain("linux-x64.sha256=07ec32bc924c3a56d8050d74f2e8d7b6cb216e58812cdab13ee0fc06a9e3b4aa\n");
    }

    [Test]
    public void TheLock_ReadsThisPlatformsBinaryHash()
    {
        var sha = new string('b', 64);
        var text = $"# c\nprotocol=1\nversion=1.2.3\nlinux-x64.url=u\nlinux-x64.sha256={new string('a', 64)}\nlinux-x64.binary_sha256={sha}\nlinux-arm64.binary_sha256=BAD\n";

        ShellReaderLock.Parse(text, "linux-x64").Should().Be(new ShellReaderLock(1, "1.2.3", sha));
        ShellReaderLock.Parse(text, "linux-arm64").Should().Be(new ShellReaderLock(1, "1.2.3", null), "a malformed hash is no hash: the reader fails closed");
    }

    [TestCase("protocol=1\nversion = 1.2.3\n")]
    [TestCase("protocol=1\n  version=1.2.3\n")]
    [TestCase("protocol=1\nversion=\nnonsense\n")]
    public void ALockOutsideTheGrammar_IsBroken_AndFailsClosed(string text)
    {
        var parsed = ShellReaderLock.Parse(text, "linux-x64");

        parsed.Should().Be(ShellReaderLock.Broken);
        parsed.IsPinned.Should().BeTrue("a broken lock must not read as unpinned");
        parsed.BinarySha256.Should().BeNull();
    }

    [Test]
    public async Task ACallCancelledDuringAStart_KillsThatProcess_AndTheNextCallStartsAfresh()
    {
        using var reader = Reader(Script($$"""
            echo start >> "{{_log}}"
            sleep 1
            {{Ready}}
            while IFS= read -r line; do
              id=$(printf '%s' "$line" | sed -E 's/.*"id":"([0-9]+)".*/\1/')
              echo "{\"id\":\"$id\",\"action_id\":\"fs.read\",\"level\":5,\"parts\":[],\"routing_kind\":null}"
            done
            """));
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            await FluentActions.Awaiting(() => reader.ReadAsync("ls", ShellReadContext.None, ct: cts.Token))
                .Should().ThrowAsync<OperationCanceledException>();

        var next = await reader.ReadAsync("ls", ShellReadContext.None);

        next.IsFailed.Should().BeFalse(next.Failure + ": the cancelled start's ready line must not answer this call");
        Starts().Should().Be(2);
    }

    [Test]
    public async Task DisposingDuringAStart_KillsTheProcess()
    {
        var reader = Reader(Script($$"""
            echo start >> "{{_log}}"
            sleep 1
            echo alive >> "{{_log}}"
            {{Ready}}
            sleep 30
            """));
        var pending = reader.ReadAsync("ls", ShellReadContext.None);
        while (Starts() == 0) await Task.Delay(20);

        reader.Dispose();
        var reading = await pending;
        await Task.Delay(1500);

        reading.IsFailed.Should().BeTrue();
        File.ReadAllLines(_log).Should().NotContain("alive", "the process was killed");
    }

    [Test]
    public void TheContext_KeepsOnlyAbsoluteFolders()
    {
        var context = ShellReadContext.From(JsonNode.Parse("""{"cwd":"/w/src","run_root":"relative","scratch_root":"/t\u0000x","home_dir":7}"""));

        context.Should().Be(new ShellReadContext("/w/src", null, null, null));
        ShellReadContext.From(null).Should().Be(ShellReadContext.None);
    }
}
