using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core.Tracking;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// The single-issue cycle's load step: the ADL path passes the issue's text and is used
/// as is; a run started with only a number reads the issue; a missing issue fails clearly.
/// </summary>
[TestFixture]
public class LoadWorkItemActivityTests
{
    private const string Repo = "acme/app";

    private sealed class FakeReader : IIssueReadClient
    {
        private readonly IssueReadResult _result;
        public int Calls { get; private set; }
        public (string Repo, int Number)? LastCall { get; private set; }
        public FakeReader(IssueReadResult result) => _result = result;

        public Task<IssueReadResult> GetIssueAsync(string repository, int issueNumber, CancellationToken ct = default)
        {
            Calls++;
            LastCall = (repository, issueNumber);
            return Task.FromResult(_result);
        }
    }

    [Test]
    public async Task GivenWorkItem_IsUsedAsIs_AndIssueIsNotRead()
    {
        var given = JsonSerializer.Serialize(new WorkItem { Number = 7, Title = "From ADL", Labels = ["tamma:auto"] });
        var reader = new FakeReader(IssueReadResult.Fail("must not be called"));

        var result = await LoadWorkItemActivity.LoadCoreAsync(given, Repo, 7, reader, CancellationToken.None);

        reader.Calls.Should().Be(0, "the ADL path already carries the issue's text");
        result.Error.Should().BeNull();
        result.Fetched.Should().BeFalse();
        result.WorkItemJson.Should().Be(given);
    }

    [Test]
    public async Task MissingWorkItem_WithNumber_ReadsTheIssue()
    {
        var reader = new FakeReader(IssueReadResult.Ok(new WorkItem
        {
            Number = 12, Title = "Add a health endpoint", Body = "GET /health returns 200", Labels = ["bug", "priority:high"],
        }));

        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 12, reader, CancellationToken.None);

        reader.Calls.Should().Be(1);
        reader.LastCall.Should().Be((Repo, 12));
        result.Error.Should().BeNull();
        result.Fetched.Should().BeTrue();

        var item = JsonSerializer.Deserialize<WorkItem>(result.WorkItemJson!)!;
        item.Number.Should().Be(12);
        item.Title.Should().Be("Add a health endpoint");
        item.Body.Should().Be("GET /health returns 200");
        item.Labels.Should().BeEquivalentTo("bug", "priority:high");
        item.Type.Should().Be("issue");
        item.Source.Should().Be(WorkIntakeSourceKind.PlatformIssue);
        item.Key.Should().Be("acme/app#12");
    }

    [Test]
    public async Task MissingIssue_FailsWithAClearMessage()
    {
        var reader = new FakeReader(IssueReadResult.Missing());

        var result = await LoadWorkItemActivity.LoadCoreAsync(null, Repo, 404, reader, CancellationToken.None);

        result.WorkItemJson.Should().BeNull();
        result.Error.Should().Be("Issue #404 was not found in acme/app.");
    }

    [Test]
    public async Task ClosedIssue_Fails()
    {
        var reader = new FakeReader(IssueReadResult.Ok(new WorkItem { Number = 3, Title = "done" }, closed: true));

        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 3, reader, CancellationToken.None);

        result.Error.Should().Be("Issue #3 in acme/app is closed.");
    }

    [Test]
    public async Task PlatformError_Fails_WithTheReason()
    {
        var reader = new FakeReader(IssueReadResult.Fail("issue read failed with HTTP 502"));

        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 5, reader, CancellationToken.None);

        result.Error.Should().Contain("Could not read issue #5").And.Contain("HTTP 502");
    }

    [Test]
    public async Task NoCallbackConfigured_Fails_InsteadOfRunningWithoutText()
    {
        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 5, client: null, CancellationToken.None);

        result.Error.Should().Contain("Engine:CallbackUrl");
    }

    [Test]
    public async Task NoNumberAndNoWorkItem_IsLeftToValidation()
    {
        var reader = new FakeReader(IssueReadResult.Fail("must not be called"));

        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 0, reader, CancellationToken.None);

        reader.Calls.Should().Be(0);
        result.Error.Should().BeNull();
        result.WorkItemJson.Should().BeEmpty();
    }

    // ── HTTP client over GET /api/engine/issues/{n}?repo= ──

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public Uri? RequestUri { get; private set; }
        public StubHandler(HttpStatusCode status, string body = "") { _status = status; _body = body; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Test]
    public async Task HttpClient_ParsesTheEngineIssueShape()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            """{"id":9,"number":9,"title":"T","state":"open","body":"B","html_url":"https://x/9","labels":[{"name":"bug"}]}""");
        var client = new HttpIssueReadClient(new HttpClient(handler), "http://api/");

        var result = await client.GetIssueAsync("acme/app", 9);

        handler.RequestUri!.ToString().Should().Be("http://api/api/engine/issues/9?repo=acme%2Fapp");
        result.Issue!.Title.Should().Be("T");
        result.Issue.Body.Should().Be("B");
        result.Issue.Labels.Should().Equal("bug");
        result.Closed.Should().BeFalse();
    }

    [Test]
    public async Task HttpClient_ReadsClosedState()
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"number":9,"title":"T","state":"closed","labels":[]}""");
        var result = await new HttpIssueReadClient(new HttpClient(handler), "http://api").GetIssueAsync("acme/app", 9);
        result.Closed.Should().BeTrue();
    }

    [Test]
    public async Task HttpClient_404_IsNotFound()
    {
        var handler = new StubHandler(HttpStatusCode.NotFound, """{"error":"issue_not_found"}""");
        var result = await new HttpIssueReadClient(new HttpClient(handler), "http://api").GetIssueAsync("acme/app", 9);
        result.NotFound.Should().BeTrue();
        result.Issue.Should().BeNull();
    }

    [Test]
    public async Task HttpClient_OtherNotFound_IsAFailure_NotAMissingIssue()
    {
        var handler = new StubHandler(HttpStatusCode.NotFound, """{"error":"tenant_not_found"}""");
        var result = await new HttpIssueReadClient(new HttpClient(handler), "http://api").GetIssueAsync("acme/app", 9);
        result.NotFound.Should().BeFalse();
        result.Error.Should().Be("issue read failed with HTTP 404");
    }

    [Test]
    public async Task HttpClient_CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = new HttpIssueReadClient(new HttpClient(new StubHandler(HttpStatusCode.OK, "{}")), "http://api");

        var act = async () => await client.GetIssueAsync("acme/app", 9, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task LoadedWorkItem_LabelsAreReadByTheCycle()
    {
        var reader = new FakeReader(IssueReadResult.Ok(new WorkItem { Number = 2, Title = "t", Labels = ["tamma:triaged"] }));

        var result = await LoadWorkItemActivity.LoadCoreAsync("", Repo, 2, reader, CancellationToken.None);

        Tamma.ElsaServer.Workflows.SingleIssueCycleWorkflow.ReadWorkItemLabels(result.WorkItemJson)
            .Should().Equal("tamma:triaged");
    }

    [Test]
    public async Task HttpClient_502_IsAFailureWithStatus()
    {
        var handler = new StubHandler(HttpStatusCode.BadGateway, """{"error":"503: platform unavailable"}""");
        var result = await new HttpIssueReadClient(new HttpClient(handler), "http://api").GetIssueAsync("acme/app", 9);
        result.NotFound.Should().BeFalse();
        result.Error.Should().Be("issue read failed with HTTP 502");
    }
}
