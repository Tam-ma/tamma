using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Story 39-4 AC4 — <see cref="PlanDocumentType"/> domain rules (per-task file map,
/// per-task testing, resolvable dependencies via the shared graph check). Pure half;
/// the subsumption/round-trip half lives in Activities.Tests (D8) — its old
/// PlanValidationHelper baseline was retired in Story 39-14.
/// </summary>
[TestFixture]
public class PlanTypeTests
{
    private static readonly PlanDocumentType Type = new();

    private static DocumentValidationResult Validate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Type.Validate(doc.RootElement);
    }

    private static IEnumerable<string> Codes(DocumentValidationResult r) => r.Violations.Select(v => v.Code);

    [Test]
    public void Valid_two_task_plan_passes()
    {
        var r = Validate(
            """
            {
              "tasks": [
                { "id": "T-1", "description": "a", "files": ["a.cs"], "dependsOn": [], "testing": "unit" },
                { "id": "T-2", "description": "b", "files": ["b.cs"], "dependsOn": ["T-1"], "testing": "integration" }
              ],
              "files": ["a.cs", "b.cs"]
            }
            """);
        r.IsValid.Should().BeTrue(string.Join(", ", Codes(r)));
    }

    // ── port of tamma-desktop #509: every later step gets the plan whole, so it is bounded ──

    private static string PlanOf(int tasks, string description) =>
        JsonSerializer.Serialize(new
        {
            tasks = Enumerable.Range(1, tasks).Select(i => new
            {
                id = $"T-{i}", description, files = new[] { $"src/f{i}.cs" }, dependsOn = Array.Empty<string>(), testing = "unit",
            }),
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [Test]
    public void A_plan_over_the_prompt_bound_is_sent_back_with_its_size_and_the_limit()
    {
        var r = Validate(PlanOf(60, new string('x', 1000)));

        var v = r.Violations.Should().ContainSingle(x => x.Code == PlanDocumentType.PlanTooLarge).Subject;
        v.Message.Should().Contain("48 KiB").And.Contain("bytes");
    }

    [Test]
    public void A_plan_within_the_bound_passes_and_whitespace_is_not_counted()
    {
        // About 40 KiB compact; indented it is well over 48 KiB.
        var compact = PlanOf(40, new string('x', 900));
        var pretty = JsonSerializer.Serialize(JsonDocument.Parse(compact).RootElement,
            new JsonSerializerOptions { WriteIndented = true }).Replace("\n", "\n" + new string(' ', 200));
        System.Text.Encoding.UTF8.GetByteCount(pretty).Should().BeGreaterThan(DocumentSizeBound.MaxPromptDocumentBytes);

        Validate(pretty).IsValid.Should().BeTrue();
    }

    [Test]
    public void The_bound_counts_bytes_not_characters()
    {
        // 30 tasks × 600 three-byte characters: about 19k characters, about 55 KiB.
        var json = PlanOf(30, new string('€', 600));
        json.Length.Should().BeLessThan(DocumentSizeBound.MaxPromptDocumentBytes);

        Codes(Validate(json)).Should().Contain(PlanDocumentType.PlanTooLarge);
    }

    [Test]
    public void Empty_plan_is_reported()
    {
        Codes(Validate("""{ "tasks": [] }""")).Should().Contain(PlanDocumentType.EmptyPlan);
    }

    [Test]
    public void Task_missing_file_map_is_reported()
    {
        var r = Validate(
            """{ "tasks": [ { "id": "T-1", "description": "a", "files": [], "testing": "unit" } ] }""");
        Codes(r).Should().Contain(PlanDocumentType.TaskMissingFileMap);
    }

    [Test]
    public void Task_missing_testing_is_reported()
    {
        var r = Validate(
            """{ "tasks": [ { "id": "T-1", "description": "a", "files": ["a.cs"], "testing": "" } ] }""");
        Codes(r).Should().Contain(PlanDocumentType.TaskMissingTesting);
    }

    [Test]
    public void Duplicate_task_id_is_reported()
    {
        var r = Validate(
            """
            { "tasks": [
              { "id": "T-1", "description": "a", "files": ["a.cs"], "testing": "unit" },
              { "id": "T-1", "description": "b", "files": ["b.cs"], "testing": "unit" }
            ] }
            """);
        Codes(r).Should().Contain(PlanDocumentType.DuplicateTaskId);
    }

    [Test]
    public void Dangling_dependency_names_the_missing_id()
    {
        var r = Validate(
            """{ "tasks": [ { "id": "T-1", "description": "a", "files": ["a.cs"], "dependsOn": ["T-9"], "testing": "unit" } ] }""");
        r.Violations.Should().Contain(v => v.Code == PlanDocumentType.DanglingDependsOn && v.Message.Contains("T-9"));
    }

    [Test]
    public void Self_dependency_is_reported()
    {
        var r = Validate(
            """{ "tasks": [ { "id": "T-1", "description": "a", "files": ["a.cs"], "dependsOn": ["T-1"], "testing": "unit" } ] }""");
        Codes(r).Should().Contain(PlanDocumentType.SelfDependsOn);
        Codes(r).Should().NotContain(PlanDocumentType.CyclicDependsOn);
    }

    [Test]
    public void Cycle_reports_path_and_no_topological_order()
    {
        var r = Validate(
            """
            { "tasks": [
              { "id": "T-1", "description": "a", "files": ["a.cs"], "dependsOn": ["T-2"], "testing": "unit" },
              { "id": "T-2", "description": "b", "files": ["b.cs"], "dependsOn": ["T-1"], "testing": "unit" }
            ] }
            """);
        Codes(r).Should().Contain(PlanDocumentType.NoTopologicalOrder);
        r.Violations.Should().Contain(v =>
            v.Code == PlanDocumentType.CyclicDependsOn && v.Message.Contains("T-1") && v.Message.Contains("T-2") && v.Message.Contains("->"));
    }

    [Test]
    public void Type_mismatch_is_malformed_payload_not_a_throw()
    {
        var r = Validate("""{ "tasks": "not-an-array" }""");
        r.IsValid.Should().BeFalse();
        Codes(r).Should().Equal(new[] { PlanDocumentType.MalformedPayload });
    }

    [Test]
    public void Contract_carries_bound_tokens_and_is_deterministic()
    {
        var contract = Type.RenderContract();
        contract.Should().Contain("\"tasks\"").And.Contain("\"files\"");
        Type.RenderContract().Should().Be(contract);
    }
}
