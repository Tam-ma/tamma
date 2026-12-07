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
        using var doc = JsonDocument.Parse(PlanOf(60, new string('x', 1000)));
        var size = DocumentSizeBound.CompactBytes(doc.RootElement).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        v.Message.Should().Contain("48 KiB").And.Contain("49,152 bytes").And.Contain(size);
    }

    [Test]
    public void The_bound_is_exactly_48_KiB()
    {
        // {"a":"…"} is 8 bytes around the string.
        using var at = JsonDocument.Parse($$"""{"a":"{{new string('x', 49_144)}}"}""");
        using var over = JsonDocument.Parse($$"""{"a":"{{new string('x', 49_145)}}"}""");
        DocumentSizeBound.CompactBytes(at.RootElement).Should().Be(49_152);
        DocumentSizeBound.Check(at.RootElement, "X", "plan").Should().BeNull();
        DocumentSizeBound.Check(over.RootElement, "X", "plan").Should().NotBeNull();
    }

    [Test]
    public void A_plan_within_the_bound_passes_and_whitespace_is_not_counted()
    {
        // About 40 KiB compact; indented it is well over 48 KiB.
        var compact = PlanOf(40, new string('x', 900));
        using var parsed = JsonDocument.Parse(compact);
        var pretty = JsonSerializer.Serialize(parsed.RootElement,
            new JsonSerializerOptions { WriteIndented = true }).Replace("\n", "\n" + new string(' ', 200));
        System.Text.Encoding.UTF8.GetByteCount(pretty).Should().BeGreaterThan(DocumentSizeBound.MaxPromptDocumentBytes);

        Validate(pretty).IsValid.Should().BeTrue();
    }

    [Test]
    public void The_bound_measures_the_plan_as_later_steps_get_it()
    {
        // Review of #677: the stored and forwarded plan is written with DocumentJson.Options,
        // which escapes non-ASCII and HTML-sensitive characters as \uXXXX (6 bytes each).
        // 10,000 '€' is about 30 KiB of UTF-8 but about 60 KiB as later steps get it.
        var euros = PlanOf(1, new string('€', 10_000));
        System.Text.Encoding.UTF8.GetByteCount(euros).Should().BeLessThan(DocumentSizeBound.MaxPromptDocumentBytes);
        Codes(Validate(euros)).Should().Contain(PlanDocumentType.PlanTooLarge);

        // The same holds for ASCII the encoder escapes: 10,000 '<' is about 60 KiB.
        Codes(Validate(PlanOf(1, new string('<', 10_000)))).Should().Contain(PlanDocumentType.PlanTooLarge);

        // And the size matches what the store writes.
        using var doc = JsonDocument.Parse(euros);
        DocumentSizeBound.CompactBytes(doc.RootElement)
            .Should().Be(System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(doc.RootElement, Tamma.Core.Documents.DocumentJson.Options)));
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
