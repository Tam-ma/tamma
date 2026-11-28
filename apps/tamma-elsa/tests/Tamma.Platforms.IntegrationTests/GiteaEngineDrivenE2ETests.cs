using System.Net;
using System.Net.Http.Json;
using NUnit.Framework;
using Tamma.Platforms.IntegrationTests.Fixtures;

namespace Tamma.Platforms.IntegrationTests;

/// <summary>Resumes a persisted stage gate on the SaaS engine through its deployed HTTP API.</summary>
[TestFixture]
[Category("Integration")]
[Category("Platforms")]
[Category("Gitea")]
[Category("GiteaE2E")]
[Category("Nightly")]
public class GiteaEngineDrivenE2ETests
{
    private EngineFullStackFixture _stack = null!;
    private HttpClient _engine = null!;

    private string Owner => _stack.Gitea.OwnerLogin;
    private string Repo => _stack.Gitea.RepoName;
    private string RepoSlug => $"{Owner}/{Repo}";

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        DockerAvailability.RequireOrSkip();

        _stack = new EngineFullStackFixture();
        await _stack.StartAsync(CancellationToken.None);
        if (!_stack.IsReady)
        {
            TestContext.Error.WriteLine(
                $"EngineFullStackFixture did not reach ready state: {_stack.NotReadyReason}\n"
                + $"API log tail:\n{_stack.ApiLogTail()}\n"
                + $"Engine log tail:\n{_stack.EngineLogTail()}");
            return;
        }

        _engine = new HttpClient { BaseAddress = new Uri(_stack.EngineBaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        _engine.DefaultRequestHeaders.Add(
            "Authorization", $"ApiKey {EngineFullStackFixture.ElsaAdminApiKey}");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        _engine?.Dispose();
        if (_stack is not null) await _stack.DisposeAsync();
    }

    private void RequireReady()
    {
        if (_stack.IsReady) return;
        if (DockerAvailability.RequireDocker)
        {
            Assert.Fail(
                $"PLATFORMS_REQUIRE_DOCKER=true but the engine full-stack fixture failed: {_stack.NotReadyReason}");
        }
        Assert.Inconclusive(
            $"EngineFullStackFixture not ready ({_stack.NotReadyReason}) — see OneTimeSetUp output.");
    }

    [Test, Timeout(180_000)]
    public async Task Only_the_matching_tenant_can_resume_a_suspended_deployment()
    {
        RequireReady();
        var tenant = _stack.Stack.TenantId;
        const int issue = 47;
        const string sha = "4710aabb";
        using var dispatch = await _engine.PostAsJsonAsync(
            "/elsa/api/workflow-definitions/deployment-pipeline/dispatch", new
            {
                input = new { tenantId = tenant, repository = RepoSlug, issueNumber = issue, mergeSha = sha }
            });
        dispatch.EnsureSuccessStatusCode();

        var decision = new { repository = RepoSlug, issueNumber = issue, mergeSha = sha, stage = "qa", decision = "reject" };
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            using var locate = await _engine.PostAsJsonAsync("/elsa/api/adl/deploy-approval/locate",
                new { tenantId = tenant, repository = RepoSlug, issueNumber = issue, mergeSha = sha, stage = "qa" });
            if (locate.IsSuccessStatusCode) break;
            Assert.That(locate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), _stack.EngineLogTail());
            await Task.Delay(500);
        }

        await _stack.RestoreAtBookmarkAsync();
        using var member = new HttpClient { BaseAddress = new Uri(_stack.ApiBaseUrl) };
        member.DefaultRequestHeaders.Authorization = new("Bearer", _stack.Stack.OwnerToken);
        member.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString());
        const string route = "/api/adl/deploy-approval/resume";
        using var foreign = await member.PostAsJsonAsync(route, decision);
        Assert.That(foreign.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        member.DefaultRequestHeaders.Remove("X-Tenant-Id");
        using var resumed = await member.PostAsJsonAsync(route, decision);
        Assert.That(resumed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var duplicate = await member.PostAsJsonAsync(route, decision);
        Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}
