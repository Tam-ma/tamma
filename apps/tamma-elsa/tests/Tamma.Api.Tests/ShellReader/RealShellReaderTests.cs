using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// End to end: the API's reader client against the real <c>tamma-shell-reader</c> pinned in
/// <c>shell-reader.lock</c> (tamma-desktop v0.1.55), checked by the embedded lock's hash as in
/// production. The commands are the roombook and gridcalc asks from Desktop's own test of the
/// release (<c>crates/tamma-shell-reader/tests/serve.rs</c>, <c>roombook_and_gridcalc</c>), with
/// the same context and dial 75, and must read as Desktop pins them.
/// CI fetches the binary with <c>fetch-shell-reader.sh</c> and names it in
/// <see cref="PathVariable"/>; on GitHub Actions a missing binary fails the test. Elsewhere it is
/// skipped (the release is linux-x64 only).
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RealShellReaderTests
{
    public const string PathVariable = "TAMMA_SHELL_READER_PATH";

    private const int Dial = 75;
    private const string Scratch = "/home/runner/scratch";
    private const string Tests = "test/ics-move.test.js test/spec.test.js test/store-move.test.js";

    /// <summary>Desktop's test context: the roombook workspace on a runner.</summary>
    private static readonly ShellReadContext Roombook = new("/home/runner/work/roombook", "/home/runner/work/roombook", Scratch, "/home/runner");

    /// <summary>Words of the context the reader must never repeat back (Desktop's <c>assert_names_only</c>).</summary>
    private static readonly string[] Withheld = { "runner", "scratch", "SPEC.md", "move.test" };

    private const string Local = "shell.run.local";

    /// <summary>Desktop's <c>roombook_and_gridcalc()</c> at v0.1.55: name, command, and the reading at dial 75.</summary>
    public static IEnumerable<TestCaseData> RoombookAndGridcalc()
    {
        // On a pin bump, copy the cases again from the new release's serve.rs.
        static TestCaseData Case(string name, string command, string action, int level, string? kind = null) =>
            new TestCaseData(command, action, level, kind).SetArgDisplayNames(name);

        // roombook v0.1.51
        yield return Case("v0151 ask 1", "cd \"$PWD\" && python3 - <<'EOF' 2>/dev/null || true\nprint('trailing spaces')\nEOF\nperl -pi -e 's/a/b/' test/move.test.js; npm run lint 2>&1 | tail -30", Local, 85);
        yield return Case("v0151 ask 2", "perl -pi -e 's/a/b/' test/a.test.js; perl -pi -e 's/c/d/' test/b.test.js; perl -pi -e 's/e/f/' test/c.test.js; npm run lint 2>&1 | tail -5", Local, 85);
        yield return Case("v0151 ask 3", "perl -pi -e 's/[ \\t]+$//' test/move.test.js && npm run lint 2>&1 | tail -2 && npm run test 2>&1 | grep -E \"^(not ok|ok) |^# (tests|pass|fail)\"", Local, 85);
        yield return Case("v0151 ask 4", "awk '/failing tests:/{f=1} f' \"$TMPDIR/run.txt\" | grep -E \"^✖|AssertionError|TypeError|ERR_MODULE|message:|Error \\[|is not a function|Cannot find\" | grep -vE \"^\\s+at \" | awk '!seen[$0]++' | head -150", "fs.read", 1);
        yield return Case("v0151 ask 5", "printf '%s\\n' '' '## Moving a booking' '' '_New. Everything above keeps working exactly as described._' >> SPEC.md && tail -3 SPEC.md", "fs.write", 25);
        yield return Case("v0151 ask 6", "for i in $(seq 1 3); do ( node --test --test-reporter=tap test/*.test.js > $TMPDIR/sa$i.txt 2>&1 & ); done; sleep 60; wait; node -e 'console.log(1)'; grep -l '^not ok' $TMPDIR/sa*.txt; grep -h -A30 '^not ok' $TMPDIR/sa*.txt | head -80", Local, 85);
        yield return Case("v0151 ask 7", "grep -c '^ok' $TMPDIR/sa*.txt; grep -h -A30 '^not ok' $TMPDIR/sa*.txt | head -60", "fs.read", 1);
        yield return Case("v0151 ask 8", "for i in 1 2 3 4; do npm run test > $TMPDIR/full$i.txt 2>&1; grep -E '^ℹ fail' $TMPDIR/full$i.txt; done; grep -h -B2 -A25 'failing tests:' $TMPDIR/full*.txt | head -150", Local, 85);
        yield return Case("v0151 ask 9", "cd \"$PWD\"; for r in 1 2 3; do for i in $(seq 1 3); do node --test test/a.test.js test/b.test.js test/c.test.js > $TMPDIR/p$r-$i.txt 2>&1 & done; wait; done 2>/dev/null; grep -l 'not ok' $TMPDIR/p*.txt", Local, 85);
        yield return Case("v0151 ask 10", "for r in 1 2; do for i in $(seq 1 3); do npm run test > $TMPDIR/q$r-$i.txt 2>&1 & done; wait; done 2>/dev/null; grep -h '^ℹ fail' $TMPDIR/q*.txt; grep -h -A30 'failing tests:' $TMPDIR/q*.txt | head -120", Local, 85);
        yield return Case("v0151 ask 11", "ps -ax -o pid,etime,command | grep -E 'node' | grep -v grep | head -20", "fs.read.outside", 90);
        // roombook v0.1.48
        yield return Case("v0148 d tmpdir", "D=$(mktemp -d \"$TMPDIR/rbv.XXXXXX\"); echo \"$D\"; cat > \"$D/verify.mjs\" <<'EOT'\nconsole.log(1)\nEOT\nnode \"$D/verify.mjs\" a b", "shell.run", 85);
        yield return Case("v0148 d scratch", $"D=$(mktemp -d {Scratch}/rb.XXXXXX); cat > \"$D/drive.mjs\" <<'EOT'\nx\nEOT\nnode \"$D/drive.mjs\"", "shell.run", 85);
        yield return Case("v0148 d /tmp", "D=$(mktemp -d /tmp/rb.XXXXXX); cat > \"$D/drive.mjs\" <<'EOT'\nx\nEOT", "fs.write.outside", 101, "always_ask");
        yield return Case("v0148 e subst", $"grep -rn \"foo\" src public | head ; sed -n '1,5p' src/move.js ; rm -rf \"$(cat {Scratch}/rb.pIou/dir)\"", "fs.delete.outside", 101, "always_ask");
        yield return Case("v0148 e literal", $"grep -rn \"foo\" src public | head ; sed -n '1,5p' src/move.js ; rm -rf {Scratch}/rb.pIou", "fs.delete.untracked", 50);
        yield return Case("v0148 bc 1", $"git diff --stat HEAD && wc -l src/move.js public/move.js && shasum -a 256 $(ls {Tests} | sort)", "fs.read.outside", 90);
        yield return Case("v0148 bc 2", $"shasum -a 256 $(printf '%s\\n' {Tests} | sort) ; git status --short", "fs.read.outside", 90);
        yield return Case("v0148 bc 3", $"for f in $(ls {Tests}); do shasum -a 256 \"$f\"; done", "fs.read.outside", 90);
        yield return Case("v0148 tee", $"ls {Tests} | sort | tee /tmp/a.sha | shasum -a 256", "fs.write.outside", 101, "always_ask");
        yield return Case("v0148 xargs", $"ls {Tests} | sort | xargs shasum -a 256 | tee {Scratch}/a.sha", "fs.read.outside", 90);
        // gridcalc v0.1.48: without the run's confirmed checks, `npm test` is the project's own code.
        yield return Case("gridcalc 8269", "npm test 2>&1 | grep -E \"passing|failing\" ; npm run lint 2>&1 | tail -3 ; echo \"exit codes: ${PIPESTATUS[*]}\"", Local, 85);
        yield return Case("gridcalc 8376", "npm test 2>&1 | tail -12 ; npm run lint 2>&1 | tail -4 ; echo \"${PIPESTATUS[@]}\" ; shasum -a 256 test/cli.test.js test/engine.test.js test/ops.test.js test/page.test.js test/sort.test.js | diff - \"$TMPDIR/red.sha\" && echo \"red tests unchanged\"", Local, 85);
        yield return Case("gridcalc zsh", "npm test 2>&1 | grep -E \"passing|failing\" ; npm run lint 2>&1 | tail -3 ; echo \"exit ${pipestatus[1]}\"", Local, 85);
        yield return Case("gridcalc bracket", "npm test 2>&1 | grep -E \"passing|failing\" ; npm run lint 2>&1 | tail -3 ; echo [lint]", Local, 85);
    }

    private ProcessShellCommandReader? _reader;

    [OneTimeSetUp]
    public void StartTheRealReader()
    {
        // Generous budgets here: this fixture checks the answers. Production's budgets are
        // checked on a reader of their own in EveryRequest_MeetsProductionsBudgets.
        _reader = Real(new ShellReaderOptions { BudgetMs = 2000, StartBudgetMs = 10_000, JudgeBudgetMs = 5000 });
    }

    [OneTimeTearDown]
    public void StopTheRealReader() => _reader?.Dispose();

    [Test]
    public async Task TheEmbeddedLock_StartsThePinnedRelease()
    {
        var reading = await _reader!.ReadAsync("ls", Roombook, Dial);

        reading.Failure.Should().BeNull("the binary's SHA-256 matches the embedded lock and the ready line is protocol 1");
        _reader.RunningVersion.Should().Be(ShellReaderLock.Embedded().Version, "the binary is the pinned release");
    }

    [TestCaseSource(nameof(RoombookAndGridcalc))]
    public async Task DesktopsAsks_ReadAsDesktopPinsThem(string command, string action, int level, string? kind)
    {
        var reading = await _reader!.ReadAsync(command, Roombook, Dial);

        reading.Failure.Should().BeNull();
        new { reading.ActionId, reading.Level, reading.RoutingKind }.Should().Be(new { ActionId = action, Level = level, RoutingKind = kind });
        foreach (var s in reading.Parts.SelectMany(p => new[] { p.Command, p.Subcommand, p.ActionId, p.Reason, p.RaisedBy, p.OpaqueCause }).OfType<string>())
        {
            s.Should().NotContainAny(new[] { "/", "@" }, "an answer carries names only, never a path or host");
            s.Should().NotContainAny(Withheld, "the reader never repeats the run's context back");
        }

        // None of them is a call the model maps: the rules decide each one.
        (await _reader.JudgePromptAsync(command, Roombook, Dial)).Should().Be(ShellJudgePrompt.ToAPerson("not_unclear"));
    }

    [Test]
    public async Task EveryRequest_MeetsProductionsBudgets()
    {
        // The API's own defaults: 3 s to start, 100 ms a read, 1 s a judge request. CI measures
        // coverage, which instruments this client on a 2-core runner, so there (as Desktop does
        // for an instrumented build) each budget is 4 times the default.
        var defaults = new ShellReaderOptions();
        var scale = Environment.GetEnvironmentVariable("COVERAGE") == "1" ? 4 : 1;
        using var reader = Real(new ShellReaderOptions
        {
            StartBudgetMs = defaults.StartBudgetMs * scale,
            BudgetMs = defaults.BudgetMs * scale,
            JudgeBudgetMs = defaults.JudgeBudgetMs * scale,
        });
        const string reply = """{"parts":[{"part":1,"actions":[{"action":"fs.read","paths":[],"hosts":[]}]}]}""";

        foreach (var data in RoombookAndGridcalc())
        {
            var command = (string)data.Arguments[0]!;
            (await reader.ReadAsync(command, Roombook, Dial)).Failure.Should().BeNull("a read within 100 ms: {0}", command);
            (await reader.JudgePromptAsync(command, Roombook, Dial)).ToPerson.Should().Be("not_unclear", "a judge prompt within 1 s: {0}", command);
            ShellJudgeVerdict.Outcomes.Should().Contain((await reader.JudgeReplyAsync(command, Roombook, Dial, reply)).Outcome,
                "a judge reply within 1 s, one of the contract's outcomes: {0}", command);
        }
    }

    /// <summary>The API's client on the pinned binary, under the embedded lock (no test hash).</summary>
    private static ProcessShellCommandReader Real(ShellReaderOptions options)
    {
        options.Path = PinnedBinary();
        return new ProcessShellCommandReader(ShellReaderLock.Embedded(), Options.Create(options), NullLogger<ProcessShellCommandReader>.Instance);
    }

    private static string PinnedBinary()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.OSArchitecture != Architecture.X64)
            Assert.Ignore("The pinned reader is a linux-x64 binary.");
        var path = Environment.GetEnvironmentVariable(PathVariable);
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Assert.Fail($"CI must fetch the pinned reader (fetch-shell-reader.sh) and name it in {PathVariable}.");
        Assert.Ignore($"No reader binary: set {PathVariable} to the pinned tamma-shell-reader.");
        return null!;
    }
}
