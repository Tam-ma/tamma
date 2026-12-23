using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Endpoints;
using Tamma.Api.Tests.Documents;
using Tamma.Core.Tasks;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Endpoints;

[TestFixture]
public class TaskGraphEndpointsTests
{
    private readonly Guid _tenant = Guid.NewGuid();

    private static string Plan(string tasks) => $$"""{"tasks":{{tasks}},"files":[]}""";

    private Mock<IDocumentInstanceRepository> Repo(params DocumentInstance[] rows)
    {
        var repo = new Mock<IDocumentInstanceRepository>(MockBehavior.Strict);
        repo.Setup(r => r.GetLatestAcceptedAsync(_tenant, "acme/web#7#task-creation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);
        return repo;
    }

    private DocumentInstance Row(string body, Guid? tenant = null, string type = "plan")
        => DocumentTestData.Row(Guid.NewGuid(), "acme/web#7#task-creation", type, "accepted", 1, body, tenant ?? _tenant);

    [Test]
    public async Task No_tenant_fails_closed_without_reading()
    {
        var repo = new Mock<IDocumentInstanceRepository>(MockBehavior.Strict);
        var result = await TaskGraphEndpoints.GetForIssue(
            "acme/web", 7, repo.Object, new DocumentTestData.FakeTenantContext(null), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);

        StatusOf(result).Should().Be(404);
        ErrorOf(result).Should().Be("no_active_tenant");
    }

    [Test]
    public async Task Missing_inputs_are_a_400()
    {
        var repo = new Mock<IDocumentInstanceRepository>(MockBehavior.Strict);
        var result = await TaskGraphEndpoints.GetForIssue(
            "", 7, repo.Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);
        StatusOf(result).Should().Be(400);
    }

    [Test]
    public async Task Returns_the_graph_of_the_accepted_task_list()
    {
        var row = Row(Plan("""[{"id":"A"},{"id":"B","dependsOn":["A"]}]"""));
        var result = await TaskGraphEndpoints.GetForIssue(
            "acme/web", 7, Repo(row).Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);

        StatusOf(result).Should().Be(200);
        var graph = (TaskGraph)Value(result).GetType().GetProperty("graph")!.GetValue(Value(result))!;
        graph.Order.Should().Equal("A", "B");
        graph.CriticalPath.Should().Equal("A", "B");
    }

    [Test]
    public async Task Ignores_a_row_from_another_tenant()
    {
        var row = Row(Plan("""[{"id":"A"}]"""), tenant: Guid.NewGuid());
        var result = await TaskGraphEndpoints.GetForIssue(
            "acme/web", 7, Repo(row).Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);

        StatusOf(result).Should().Be(404);
        ErrorOf(result).Should().Be("task_list_not_found");
    }

    [Test]
    public async Task A_cycle_in_the_stored_list_is_a_422_naming_the_cycle()
    {
        var row = Row(Plan("""[{"id":"A","dependsOn":["B"]},{"id":"B","dependsOn":["A"]}]"""));
        var result = await TaskGraphEndpoints.GetForIssue(
            "acme/web", 7, Repo(row).Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);

        StatusOf(result).Should().Be(422);
        ErrorOf(result).Should().Be("invalid_task_graph");
        Prop(result, "message").Should().Be("Cyclic dependsOn: A -> B -> A");
    }

    [Test]
    public async Task Only_non_plan_documents_is_a_404()
    {
        var row = Row(Plan("""[{"id":"A"}]"""), type: "test-spec");
        var result = await TaskGraphEndpoints.GetForIssue(
            " acme/web ", 7, Repo(row).Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);

        StatusOf(result).Should().Be(404);
    }

    [TestCase(0)]
    [TestCase(null)]
    public async Task A_missing_or_bad_issue_number_is_a_400(int? issue)
    {
        var repo = new Mock<IDocumentInstanceRepository>(MockBehavior.Strict);
        var result = await TaskGraphEndpoints.GetForIssue(
            "acme/web", issue, repo.Object, new DocumentTestData.FakeTenantContext(_tenant), DocumentTestData.EngineAccess(), DocumentTestData.Engine, CancellationToken.None);
        StatusOf(result).Should().Be(400);
    }

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;
    private static object Value(IResult result) => (result as IValueHttpResult)!.Value!;
    private static string? ErrorOf(IResult result) => Prop(result, "error");
    private static string? Prop(IResult result, string name)
    {
        var value = (result as IValueHttpResult)?.Value;
        return value?.GetType().GetProperty(name)?.GetValue(value) as string;
    }
}
