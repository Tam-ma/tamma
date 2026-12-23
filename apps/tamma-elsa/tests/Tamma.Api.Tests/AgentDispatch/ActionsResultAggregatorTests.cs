using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.AgentDispatch;

/// <summary>
/// Story 38-2 (AC4) / Epic 31 P3 (seam 6) — the server-side collect aggregation,
/// now over the resolved platform driver. Exercises the multi-read merge
/// (artifact / PR / branch file-changes / head SHA) against the platform fakes,
/// and the §4 skip-with-audit posture for typed <c>capability_unsupported</c>
/// sub-reads.
/// </summary>
[TestFixture]
public class ActionsResultAggregatorTests
{
    private const string Owner = "acme";
    private const string Name = "widgets";
    private const long RunId = 99;
    private readonly Guid _tenant = Guid.NewGuid();

    private FakePlatformActionsClient _actions = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private RecordingEventRepository _events = null!;

    [SetUp]
    public void SetUp()
    {
        _actions = new FakePlatformActionsClient();
        _client = new Mock<IGitPlatformClient>(MockBehavior.Loose);
        _events = new RecordingEventRepository();

        // Loose-mock defaults answer null PlatformResults; make the git reads
        // answer typed empties so the merge logic (not mock plumbing) decides.
        _client
            .Setup(c => c.ListOpenPullRequestsForBranchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromOk(Array.Empty<PullRequest>()));
        _client
            .Setup(c => c.ListBranchFileChangesAsync(It.IsAny<ListBranchFileChangesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PrFile>>.FromOk(Array.Empty<PrFile>()));
        _client
            .Setup(c => c.GetBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromError(new PlatformError.NotFound()));
    }

    private ActionsResultAggregator Sut() => new(_events);

    private FakePlatformDriver Driver(bool withActions = true) =>
        new(_client.Object, withActions ? _actions : null);

    private static CollectAgentRunRequest Request(string conclusion = "success") => new()
    {
        BranchName = "tamma/issue-42",
        Conclusion = conclusion,
        AgentProvider = "claude-code",
        DurationSeconds = 123,
        CorrelationId = "sess_abc",
    };

    private static byte[] BuildArtifactZip(string resultJson, string entryName = "result.json")
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(resultJson);
        }
        return ms.ToArray();
    }

    private void SeedResultArtifact(string resultJson)
    {
        _actions.OnListArtifacts = _ => PlatformResult<IReadOnlyList<Artifact>>.FromOk(
            new[] { new Artifact("500", "tamma-result", 100, "https://ci/artifact/500") });
        _actions.ArtifactBytes["500"] = BuildArtifactZip(resultJson);
    }

    // A review's result plus the exact-string check it uploads after it (runner 1.16.0+).
    private void SeedReviewWithExactCheck(string session, string exactJson)
    {
        _actions.OnListArtifacts = _ => PlatformResult<IReadOnlyList<Artifact>>.FromOk(new[]
        {
            new Artifact("500", "tamma-result", 100, "https://ci/artifact/500"),
            new Artifact("501", "tamma-exact-check", 100, "https://ci/artifact/501"),
        });
        _actions.ArtifactBytes["500"] = BuildArtifactZip($@"{{ ""success"": true, ""task"": ""review"", ""tamma_session_id"": ""{session}"",
            ""commit_sha"": ""abc"", ""review"": {{ ""decision"": ""approve"", ""summary"": ""fine"", ""comments"": [] }},
            ""phases"": [{{ ""phase"": ""setup"", ""ms"": 10 }}, {{ ""phase"": ""collect"", ""ms"": 5 }}] }}");
        _actions.ArtifactBytes["501"] = BuildArtifactZip(exactJson, "tamma-exact-check.json");
    }

    private static PullRequest Pr(int number, string url) => new(
        number.ToString(), "PR", null, "tamma/issue-42", "main",
        PullRequestState.Open, false, url, "bot", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Test]
    public async Task Aggregate_UsesArtifactWhenAvailable()
    {
        SeedResultArtifact(@"{
            ""success"": true, ""task"": ""implement"", ""issue_number"": 42,
            ""branch_name"": ""tamma/issue-42"", ""tamma_session_id"": ""sess_abc"",
            ""files_changed"": [""a.ts""], ""pr_number"": 7, ""commit_sha"": ""abc"",
            ""tokens_used"": 1000, ""duration_seconds"": 60, ""agent_provider"": ""claude-code""
        }");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.Success.Should().BeTrue("mediation succeeded");
        result.AgentSuccess.Should().BeTrue();
        result.PrNumber.Should().Be(7);
        result.CommitSha.Should().Be("abc");
        result.CommitShaFromResult.Should().BeTrue();
        result.TokensUsed.Should().Be(1000);
        result.FilesChanged.Should().ContainSingle().Which.Should().Be("a.ts");
        result.CredentialSource.Should().Be("installation");
        _events.Appended.Should().BeEmpty("nothing was skipped — no audit event");
    }

    /// <summary>What a run wrote about itself never makes it a success; the platform's conclusion decides.</summary>
    [TestCase("success", true, true)]
    [TestCase("success", false, false)]
    [TestCase("failure", true, false)]
    [TestCase("cancelled", true, false)]
    [TestCase("timed_out", true, false)]
    [TestCase("failure", false, false)]
    public async Task Aggregate_ASuccess_NeedsTheResultAndTheRunsConclusion(string conclusion, bool written, bool expected)
    {
        SeedResultArtifact($@"{{
            ""success"": {(written ? "true" : "false")}, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""files_changed"": [""a.ts""], ""commit_sha"": ""abc"", ""agent_log_summary"": ""all tests pass, step done""
        }}");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request(conclusion));

        result.AgentSuccess.Should().Be(expected);
        result.AgentLogSummary.Should().Be("all tests pass, step done", "it is kept as what the agent said");
        if (!expected && written) result.ErrorMessage.Should().Contain(conclusion);
    }

    private const string ScannedSha = "9f2c1a7d4b6e8c05f31a2b4d6e8f0a1c3d5e7f90";

    private void BranchHeadIs(string? sha) => _client
        .Setup(c => c.GetBranchAsync(Owner, Name, "tamma/issue-42", It.IsAny<CancellationToken>()))
        .ReturnsAsync(sha is null
            ? PlatformResult<Branch>.FromError(new PlatformError.Unknown("boom"))
            : PlatformResult<Branch>.FromOk(new Branch("tamma/issue-42", sha, false)));

    private static string ScanArtifact(string? headSha, string session = "sess_abc") => $@"{{
            ""success"": true, ""task"": ""security-scan"", ""issue_number"": 42,
            ""branch_name"": ""tamma/issue-42"", ""tamma_session_id"": ""{session}"",
            ""files_changed"": [], ""pr_number"": 7, ""commit_sha"": ""{headSha}"",
            ""tokens_used"": 0, ""duration_seconds"": 60, ""agent_provider"": ""tamma-scan"", ""review"": null,
            ""security_scan"": {{ ""status"": ""passed"", ""truncated"": false{(headSha is null ? "" : $@", ""head_sha"": ""{headSha}""")},
                ""scanners"": [{{""name"": ""gitleaks"", ""kind"": ""secrets"", ""status"": ""ran""}}], ""findings"": [] }}
        }}";

    [Test]
    public async Task Aggregate_AScanForTheCommitTheBranchIsAt_IsUsed()
    {
        SeedResultArtifact(ScanArtifact(ScannedSha));
        BranchHeadIs(ScannedSha);

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.AgentSuccess.Should().BeTrue();
        Tamma.Core.Security.SecurityScanReport.Parse(result.SecurityScanJson)!.HeadSha.Should().Be(ScannedSha);
    }

    [Test]
    public async Task Aggregate_AScanForAnotherCommit_IsNotUsed()
    {
        SeedResultArtifact(ScanArtifact(ScannedSha));
        BranchHeadIs("1111111111111111111111111111111111111111"); // the branch moved after the scan

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.SecurityScanJson.Should().BeNull("a result for another commit says nothing about this one");
        result.AgentSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("is for commit").And.Contain("now at");
    }

    [Test]
    public async Task Aggregate_AScanThatNamesNoCommit_OrABranchThatCannotBeRead_IsNotUsed()
    {
        SeedResultArtifact(ScanArtifact(null));
        BranchHeadIs(ScannedSha);
        var unnamed = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        unnamed.SecurityScanJson.Should().BeNull();
        unnamed.ErrorMessage.Should().Contain("does not say which commit");

        SeedResultArtifact(ScanArtifact(ScannedSha));
        BranchHeadIs(null);
        var unreadable = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        unreadable.SecurityScanJson.Should().BeNull("unverifiable is not used, never passed");
        unreadable.AgentSuccess.Should().BeFalse();
    }

    [Test]
    public async Task Aggregate_AResultFromAnotherSession_IsNotUsed()
    {
        // Reviews of several issues share the base branch. Another session's verdict must
        // never be read as this one's, whatever woke the wait.
        SeedResultArtifact(@"{
            ""success"": true, ""task"": ""review"", ""tamma_session_id"": ""adl-9-review-security-0"",
            ""files_changed"": [], ""commit_sha"": ""abc"",
            ""review"": { ""decision"": ""approve"", ""summary"": ""fine"", ""comments"": [] }
        }");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.ReviewDecision.Should().BeNull("an approve for another pull request is not an approve for this one");
        result.AgentSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("adl-9-review-security-0").And.Contain("not used");
    }

    [Test]
    public async Task Aggregate_AReviewThatNamesNoCommit_IsNotUsed_AndTheLiveHeadNeverStandsIn()
    {
        // The branch head is readable, but it is not what the review says it reviewed.
        BranchHeadIs(ScannedSha);
        SeedResultArtifact(@"{
            ""success"": true, ""task"": ""review"", ""tamma_session_id"": ""sess_abc"",
            ""files_changed"": [],
            ""review"": { ""decision"": ""approve"", ""summary"": ""fine"", ""comments"": [] }
        }");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.ReviewDecision.Should().BeNull("a verdict with no commit cannot be tied to what is merged");
        result.AgentSuccess.Should().BeFalse();
        result.CommitSha.Should().BeEmpty("the live head is never reported as the reviewed commit");
        result.ErrorMessage.Should().Be(ActionsResultAggregator.ReviewWithoutCommit);
    }

    [Test]
    public async Task Aggregate_CarriesTheSecurityScanReport()
    {
        BranchHeadIs("abc");
        SeedResultArtifact(@"{
            ""success"": true, ""task"": ""security-scan"", ""issue_number"": 42,
            ""branch_name"": ""tamma/issue-42"", ""tamma_session_id"": ""sess_abc"",
            ""files_changed"": [], ""pr_number"": 7, ""commit_sha"": ""abc"",
            ""tokens_used"": 0, ""duration_seconds"": 60, ""agent_provider"": ""tamma-scan"",
            ""review"": null,
            ""security_scan"": {
                ""status"": ""passed"", ""truncated"": false, ""head_sha"": ""abc"",
                ""scanners"": [{""name"": ""gitleaks"", ""kind"": ""secrets"", ""status"": ""ran"", ""reason"": null}],
                ""findings"": [{""scanner"": ""gitleaks"", ""kind"": ""secrets"", ""severity"": ""critical"",
                               ""rule"": ""aws-access-token"", ""title"": ""AWS access token"", ""file"": ""src/a.cs"", ""line"": 12}]
            }
        }");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        var report = Tamma.Core.Security.SecurityScanReport.Parse(result.SecurityScanJson);
        report.Should().NotBeNull();
        report!.Findings.Should().ContainSingle().Which.File.Should().Be("src/a.cs");
        Tamma.Core.Security.SecurityScanGate.Evaluate(report).Status.Should().Be("blocked",
            "the runner's own status is not trusted; the finding decides");
    }

    [Test]
    public async Task Aggregate_WithoutAScanReport_CarriesNone()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""security_scan"": null }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.SecurityScanJson.Should().BeNull();
    }

    [Test]
    public async Task Aggregate_CarriesTheAgentModel()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""commit_sha"": ""abc"", ""agent_model"": ""claude-opus-5-5"" }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.AgentModel.Should().Be("claude-opus-5-5");
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"agentModel\":\"claude-opus-5-5\"");
    }

    [Test]
    public async Task Aggregate_CarriesThePhaseTiming()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""phases"": [{ ""phase"": ""setup"", ""ms"": 1500 }, { ""phase"": ""agent"", ""ms"": 60000 }] }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.Phases.Should().Equal(
            new Tamma.Activities.AgentDispatch.Models.AgentRunPhase("setup", 1500),
            new Tamma.Activities.AgentDispatch.Models.AgentRunPhase("agent", 60000));
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"phases\":[{\"phase\":\"setup\",\"ms\":1500}");
    }

    [Test]
    public async Task Aggregate_CarriesTheMeasuredTests()
    {
        SeedResultArtifact(@"{ ""success"": false, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""tests"": [{ ""phase"": ""red"", ""source"": ""report"", ""format"": ""trx"", ""exit_code"": 1,
            ""timed_out"": false, ""counts"": { ""passed"": 3, ""failed"": 1, ""skipped"": 0 }, ""passed"": [], ""failed"": [""A.B""],
            ""skipped"": [], ""tail"": ""1 failed"" }] }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.Tests.Should().ContainSingle().Which.Failed.Should().Equal("A.B");
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"tests\":[{\"phase\":\"red\",\"source\":\"report\",\"format\":\"trx\",\"exitCode\":1");
    }

    [Test]
    public async Task Aggregate_CarriesWhatTheJobCouldNotRun()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""unavailable"": [{ ""name"": ""A.Db"", ""needs"": ""docker"" }], ""refused_addresses"": [""a.test:443""] }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"unavailable\":[{\"name\":\"A.Db\",\"needs\":\"docker\"}]")
            .And.Contain("\"refusedAddresses\":[\"a.test:443\"]");
    }

    [Test]
    public async Task Aggregate_CarriesTheTestCheck()
    {
        SeedResultArtifact(@"{ ""success"": false, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""test_check"": { ""red"": { ""outcome"": ""refused"", ""attempts"": 2, ""reasons"": [""broke_old_tests""],
            ""new_failing"": [], ""broken"": [""Old.Test""], ""environment"": [], ""already_passing"": [], ""guards"": [] }, ""green"": null } }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.TestCheck!.Red!.Broken.Should().Equal("Old.Test");
        System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .Should().Contain("\"testCheck\":{\"red\":{\"outcome\":\"refused\",\"attempts\":2,\"reasons\":[\"broke_old_tests\"]");
    }

    [Test]
    public async Task Aggregate_DropsTheMeasuredTestsAndCheck_OfAnotherSessionsResult()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""tamma_session_id"": ""sess_other"",
            ""commit_sha"": ""abc"", ""tests"": [{ ""phase"": ""green"", ""source"": ""report"", ""counts"": { ""passed"": 1 },
            ""passed"": [""A.B""], ""tail"": """" }], ""unavailable"": [{ ""name"": ""A.C"", ""needs"": ""docker"" }], ""refused_addresses"": [""a.test:443""],
            ""test_check"": { ""red"": { ""outcome"": ""passed"", ""attempts"": 1 }, ""green"": { ""outcome"": ""passed"", ""failing"": [] } } }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.AgentSuccess.Should().BeFalse();
        result.Tests.Should().BeNull("another session's measurements must not be recorded under this one");
        result.TestCheck.Should().BeNull("another session's checks must not be recorded under this one");
        result.Unavailable.Should().BeNull();
        result.RefusedAddresses.Should().BeNull();
    }

    private const string ProvenCheck = @"{ ""ms"": 4200, ""exact_check"": [{ ""id"": ""ASK-1.1"", ""outcome"": ""proven"", ""places"": 1, ""cap_hit"": false,
        ""runs"": [{ ""place"": 1, ""point"": ""first"", ""caught"": true, ""failing_count"": 1, ""failing"": [""a > b""], ""ms"": 40 }] }] }";

    [Test]
    public async Task Aggregate_ReadsTheReviewsExactCheck_FromItsOwnArtifact_AndTimesItLast()
    {
        SeedReviewWithExactCheck("sess_abc", ProvenCheck);
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.ExactCheck!.Single().Outcome.Should().Be("proven");
        result.Phases!.Select(p => (p.Phase, p.Ms)).Should().Equal(("setup", 10L), ("collect", 5L), ("exact", 4200L));
    }

    [Test]
    public async Task Aggregate_DropsTheExactCheck_OfAnotherSessionsReview()
    {
        SeedReviewWithExactCheck("sess_other", ProvenCheck);
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.ExactCheck.Should().BeNull("another session's exact-string check must not prove this one's strings");
    }

    [Test]
    public async Task Aggregate_WithoutAnExactCheckArtifact_ReportsNone()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""review"", ""tamma_session_id"": ""sess_abc"", ""commit_sha"": ""abc"",
            ""review"": { ""decision"": ""approve"", ""summary"": ""fine"", ""comments"": [] } }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.ReviewDecision.Should().NotBeNull();
        result.ExactCheck.Should().BeNull();
    }

    [Test]
    public async Task Aggregate_RemovesCredentialShapes_FromTheReview_ButKeepsTheReportExact()
    {
        const string fakeToken = "ghp_FAKE0123456789abcdefFAKE";
        SeedResultArtifact($@"{{ ""success"": true, ""task"": ""review"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"",
            ""review"": {{ ""decision"": ""request_changes"", ""summary"": ""found {fakeToken} in config"",
                ""comments"": [{{ ""file"": ""cfg.ts"", ""line"": 3, ""comment"": ""remove {fakeToken}"", ""severity"": ""major"" }}] }},
            ""report"": {{ ""count"": 2, ""statement"": ""UPDATE users SET api_key = 'abc123' WHERE id = 5"" }} }}");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.ReviewDecision.Should().Be("request_changes");
        result.ReviewSummary.Should().NotContain(fakeToken);
        result.ReviewComments!.Single().Comment.Should().Be("remove [REDACTED]");
        result.ReviewComments!.Single().File.Should().Be("cfg.ts");
        // The report is not redacted: the db flow re-runs this statement exactly.
        System.Text.Json.JsonDocument.Parse(result.ReportJson!).RootElement.GetProperty("statement").GetString()
            .Should().Be("UPDATE users SET api_key = 'abc123' WHERE id = 5");
    }

    [Test]
    public async Task Aggregate_RemovesCredentialShapes_FromTheLogTailAndTheError()
    {
        // Synthetic value with a real token shape; the runner only removes its own env values.
        const string fakeToken = "ghp_FAKE0123456789abcdefFAKE";
        SeedResultArtifact($@"{{ ""success"": false, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""error_message"": ""push to https://u:{fakeToken}@github.com failed"",
            ""agent_log_summary"": ""line one\nprinted {fakeToken}\nline three"" }}");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request("failure"));

        result.AgentLogSummary.Should().NotContain(fakeToken).And.Be("line one\nprinted [REDACTED]\nline three");
        result.ErrorMessage.Should().NotContain(fakeToken).And.Contain("https://[REDACTED]@github.com");
    }

    [Test]
    public async Task Aggregate_AFailedRun_CarriesWhyTheAgentStopped()
    {
        SeedResultArtifact(@"{ ""success"": false, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""failure_kind"": ""quota_exhausted"" }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.AgentSuccess.Should().BeFalse();
        result.FailureKind.Should().Be("quota_exhausted");
    }

    [Test]
    public async Task Aggregate_ASucceededRun_CarriesNoFailureKind()
    {
        SeedResultArtifact(@"{ ""success"": true, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"",
            ""commit_sha"": ""abc"", ""failure_kind"": ""quota_exhausted"" }");
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());
        result.FailureKind.Should().BeNull();
    }

    [Test]
    public async Task Aggregate_FallsBackToGitState_WhenArtifactMissing()
    {
        // Post-swap fallback: FilesChanged from the branch file-change read,
        // CommitSha from the branch tip. (The pre-swap base...head compare —
        // and its commit COUNT — did not survive the platform abstraction;
        // CommitsCount is 0 = "not computed".)
        _client
            .Setup(c => c.ListBranchFileChangesAsync(It.IsAny<ListBranchFileChangesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PrFile>>.FromOk(new[]
            {
                new PrFile("src/x.ts", PrFileStatus.Modified, 5, 3),
                new PrFile("src/y.ts", PrFileStatus.Added, 20, 0),
            }));
        _client
            .Setup(c => c.GetBranchAsync(Owner, Name, "tamma/issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("tamma/issue-42", "head-sha", false)));

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request("failure"));

        result.AgentSuccess.Should().BeFalse();
        result.CommitSha.Should().Be("head-sha");
        result.CommitShaFromResult.Should().BeFalse("the live head can be someone else's push");
        result.FilesChanged.Should().HaveCount(2);
        result.ErrorMessage.Should().Contain("failure");
        result.ErrorMessage.Should().Contain("no result artifact");
    }

    [Test]
    public async Task Aggregate_IncludesPullRequestWhenFound()
    {
        _client
            .Setup(c => c.ListOpenPullRequestsForBranchAsync(
                Owner, Name, "tamma/issue-42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromOk(new[]
            {
                Pr(11, "https://github.com/acme/widgets/pull/11"),
            }));

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.PrNumber.Should().Be(11);
        result.PrUrl.Should().Be("https://github.com/acme/widgets/pull/11");
    }

    [Test]
    public async Task Aggregate_ChecksPassed_IsUnknown_PostSwap()
    {
        // Check-run reads are platform-specific and not abstracted: null =
        // "unknown", the same value a still-pending check produced pre-swap.
        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.ChecksPassed.Should().BeNull();
    }

    [Test]
    public async Task Aggregate_IgnoresExpiredArtifacts()
    {
        // SizeBytes 0 + empty URL is the platform model's "expired" encoding.
        _actions.OnListArtifacts = _ => PlatformResult<IReadOnlyList<Artifact>>.FromOk(
            new[] { new Artifact("500", "tamma-result", 0, "") });

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.TokensUsed.Should().Be(0);
        result.AgentProvider.Should().Be("claude-code");
    }

    [Test]
    public async Task Aggregate_OversizedResultJsonInZip_IsRejected()
    {
        var hugePayload = new string('z', (int)(AgentResultArtifactParser.MaxResultJsonBytes + 1024));
        var json = $@"{{
            ""success"": true, ""task"": ""implement"", ""issue_number"": 42,
            ""branch_name"": ""tamma/issue-42"", ""tamma_session_id"": ""sess_abc"",
            ""files_changed"": [], ""commit_sha"": ""abc123"", ""agent_log_summary"": ""{hugePayload}""
        }}";
        SeedResultArtifact(json);

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request("success"));

        result.AgentSuccess.Should().BeFalse("a run whose result cannot be read is not a success");
        result.ErrorMessage.Should().Contain("'result.json' is too large");
        result.TokensUsed.Should().Be(0, "artifact was rejected so no tokens carried over");
        result.AgentLogSummary.Should().BeNull("no artifact means no log summary");
    }

    private const string GoodResult = @"{ ""success"": true, ""task"": ""implement"", ""tamma_session_id"": ""sess_abc"", ""commit_sha"": ""abc"" }";

    private static byte[] ZipOf(params string[] entryNames)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in entryNames)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(GoodResult);
            }
        }
        return ms.ToArray();
    }

    /// <summary>A green run counts only with exactly one readable result; every other case says why.</summary>
    [TestCase("missing", "no artifact named 'tamma-result'")]
    [TestCase("listing-failed", "could not be listed")]
    [TestCase("expired", "has expired")]
    [TestCase("download-failed", "could not be downloaded")]
    [TestCase("empty", "is empty")]
    [TestCase("not-a-zip", "could not be downloaded or opened")]
    [TestCase("not-json", "not a result Tamma can read")]
    [TestCase("other-case-artifact", "no artifact named 'tamma-result'")]
    [TestCase("two-artifacts", "2 artifacts named 'tamma-result'")]
    [TestCase("no-file", "holds 0 files named 'result.json'")]
    [TestCase("nested-file", "holds 0 files named 'result.json'")]
    [TestCase("other-name-ending", "holds 0 files named 'result.json'")]
    [TestCase("other-case-file", "holds 0 files named 'result.json'")]
    [TestCase("two-files", "holds 2 files named 'result.json'")]
    public async Task Aggregate_AGreenRunWithoutOneReadableResult_IsNotASuccess(string kind, string reason)
    {
        static Artifact A(string id, string name = "tamma-result") => new(id, name, 100, $"https://ci/artifact/{id}");
        IReadOnlyList<Artifact> listed = kind switch
        {
            "missing" => new[] { A("500", "tamma-agent-output") },
            "expired" => new[] { new Artifact("500", "tamma-result", 0, "") },
            "other-case-artifact" => new[] { A("500", "Tamma-Result") },
            "two-artifacts" => new[] { A("500"), A("501") },
            _ => new[] { A("500") },
        };
        _actions.OnListArtifacts = _ => kind == "listing-failed"
            ? PlatformResult<IReadOnlyList<Artifact>>.FromError(new PlatformError.Unknown("boom"))
            : PlatformResult<IReadOnlyList<Artifact>>.FromOk(listed);
        if (kind != "download-failed")
        {
            _actions.ArtifactBytes["501"] = ZipOf("result.json");
            _actions.ArtifactBytes["500"] = kind switch
            {
                "empty" => Array.Empty<byte>(),
                "not-a-zip" => Encoding.UTF8.GetBytes(GoodResult),
                "not-json" => BuildArtifactZip("not json"),
                "no-file" => ZipOf("other.json"),
                "nested-file" => ZipOf("a/result.json"),
                "other-name-ending" => ZipOf("my-result.json"),
                "other-case-file" => ZipOf("Result.json"),
                "two-files" => ZipOf("result.json", "result.json"),
                _ => ZipOf("result.json"),
            };
        }

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.Success.Should().BeTrue("the read itself worked");
        result.AgentSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(reason);
        _events.Appended.Should().BeEmpty("the platform can have a result; this run has none");
    }

    [Test]
    public async Task Aggregate_ReadsTheOneExactName_AmongSimilarOnes()
    {
        _actions.OnListArtifacts = _ => PlatformResult<IReadOnlyList<Artifact>>.FromOk(new[]
        {
            new Artifact("499", "TAMMA-RESULT", 100, "https://ci/artifact/499"),
            new Artifact("500", "tamma-result", 100, "https://ci/artifact/500"),
        });
        _actions.ArtifactBytes["500"] = ZipOf("a/result.json", "result.json");

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.AgentSuccess.Should().BeTrue();
        result.CommitSha.Should().Be("abc");
    }

    /// <summary>
    /// GitLab lists a pipeline's jobs, never an artifact by the name the workflow gave it, so no
    /// result can be read there and the pipeline's conclusion decides.
    /// </summary>
    [TestCase("success", true)]
    [TestCase("failure", false)]
    public async Task Aggregate_WhereThePlatformHasNoNamedArtifacts_TheConclusionDecides(string conclusion, bool expected)
    {
        _actions.OnListArtifacts = _ => throw new InvalidOperationException("must not be asked");
        var driver = new FakePlatformDriver(_client.Object, _actions)
        {
            Kind = PlatformKind.GitLab,
            Capabilities = PlatformKindCapabilityMatrix.DefaultsFor(PlatformKind.GitLab),
        };

        var result = await Sut().AggregateAsync(driver, _tenant, Owner, Name, RunId, Request(conclusion));

        result.AgentSuccess.Should().Be(expected);
        _events.Appended.Should().ContainSingle().Which.Tags.Should().Contain("result_artifact");
    }

    // ===================================================================
    // §4 — capability_unsupported sub-reads SKIP WITH AUDIT, never throw
    // ===================================================================

    [Test]
    public async Task Aggregate_ArtifactListingUnsupported_SkipsWithOneAuditEvent_NeverThrows()
    {
        _actions.OnListArtifacts = _ => PlatformResult<IReadOnlyList<Artifact>>.FromError(
            new PlatformError.InvalidRequest(PlatformErrorText.CapabilityUnsupportedCode, "no artifact API"));

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.Success.Should().BeTrue("a capability-skipped source degrades the merge, never fails it");
        result.AgentSuccess.Should().BeTrue("this platform cannot have a result, so the conclusion decides");
        result.TokensUsed.Should().Be(0);

        var evt = _events.Appended.Should().ContainSingle().Subject;
        evt.Type.Should().Be(ActionsResultAggregator.CollectStepSkippedEventType);
        evt.Tags.Should().Contain("capability_unsupported").And.Contain("result_artifact");
        evt.TenantId.Should().Be(_tenant);
    }

    [Test]
    public async Task Aggregate_FileChangeReadUnsupported_SkipsWithAuditEvent()
    {
        _client
            .Setup(c => c.ListBranchFileChangesAsync(It.IsAny<ListBranchFileChangesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PrFile>>.FromError(
                new PlatformError.InvalidRequest(PlatformErrorText.CapabilityUnsupportedCode, "no commit reads")));

        var result = await Sut().AggregateAsync(Driver(), _tenant, Owner, Name, RunId, Request());

        result.Success.Should().BeTrue();
        result.FilesChanged.Should().BeEmpty();
        _events.Appended.Should().ContainSingle()
            .Which.Tags.Should().Contain("file_changes");
    }

    [Test]
    public async Task Aggregate_DriverWithoutActionsSurface_SkipsArtifactWithAuditEvent()
    {
        var result = await Sut().AggregateAsync(Driver(withActions: false), _tenant, Owner, Name, RunId, Request());

        result.Success.Should().BeTrue();
        _events.Appended.Should().ContainSingle()
            .Which.Tags.Should().Contain("result_artifact");
    }

    private sealed class RecordingEventRepository : IEventRepository
    {
        public ConcurrentBag<DomainEvent> Appended { get; } = new();
        public Task<DomainEvent> AppendAsync(DomainEvent evt) { Appended.Add(evt); return Task.FromResult(evt); }
        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit) => Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
    }
}
