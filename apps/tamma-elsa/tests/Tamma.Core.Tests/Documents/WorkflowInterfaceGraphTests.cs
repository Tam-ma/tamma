using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core;
using Tamma.Core.Documents;

namespace Tamma.Core.Tests.Documents;

/// <summary>
/// The graph-walk build test over the static workflow interface declarations
/// (Story 39-2 AC4; Design Decision D6). Same posture as
/// <c>ContractBindingTests.KnownContractViolations</c>: a ratchet allowlist of
/// not-yet-implemented type keys that may only shrink as 39-3/39-4 land.
/// </summary>
[TestFixture]
public class WorkflowInterfaceGraphTests
{
    private static readonly Regex Kebab = new("^[a-z0-9]+(-[a-z0-9]+)*$");

    /// <summary>
    /// Type keys whose <see cref="IDocumentType"/> implementation is still pending
    /// (39-3/39-4). Starts as ALL 10 vocabulary keys; may only SHRINK. When a key
    /// becomes registered, it must be removed from this set — a stale entry (a
    /// pending key that is now registered) fails <see cref="Pending_entry_is_not_already_registered"/>.
    /// </summary>
    private static readonly HashSet<DocumentTypeKey> PendingImplementations = new()
    {
        // EMPTY — Story 39-3 registered Findings/AmbiguityAssessment/Clarification/
        // Decomposition and Story 39-4 registered the remaining six (Plan, Design,
        // Review, TriageDecision, Diagnosis, TestSpec). The vocabulary is complete, so
        // NO type key is pending; a re-added entry for a registered key fails
        // Pending_entry_is_not_already_registered by design.
    };

    [Test]
    public void Declared_edge_count_is_pinned()
    {
        // Adding/removing a workflow declaration is a conscious edit. The D6 seed
        // maps the README document-type table onto real Elsa DefinitionIds
        // (plan-generation + task-creation both produce 'plan'; plan-review /
        // task-review / code-review all produce 'review'; blocker-diagnosis +
        // debugging both produce 'diagnosis').
        // Story 39-15 — 15 → 16: added the triage-context-gathering → findings edge (the split
        // Findings binding); triage-po-decision now consumes [findings]/produces triage-decision.
        // Story 41-2 — 16 → 17: added the acceptance-criteria-authoring edge (consumes
        // [clarification, findings], produces acceptance-criteria). Epic-41 rule 1 clause (f):
        // the pin is a conscious edit, exactly one per NEW PRODUCING WORKFLOW — 41-1b registered
        // six document TYPES and deliberately moved no edge (its D2); 41-1c registered prose and
        // moved none either.
        // Story 41-9 — 17 → 18: added the adr-authoring edge (consumes [design, findings],
        // produces prose). Same lockstep, same reason: one conscious edit per producing workflow.
        // Story 41-3 — 18 → 19: added the backlog-prioritization edge (consumes
        // [triage-decision, findings], produces backlog-ordering). Same lockstep.
        // Story 41-22 — 19 → 22: three producing workflows, three edges (incident-diagnosis →
        // diagnosis; incident-response-plan [diagnosis] → plan; incident-postmortem
        // [diagnosis, plan] → prose). The incident-response sequencer produces nothing.
        // Story 41-13 — 22 → 23: added the test-plan-authoring edge (consumes
        // [acceptance-criteria, findings], produces test-plan). One edge, one producing workflow.
        // Story 41-14 — 23 → 24: added the exploratory-charter edge (consumes [test-plan,
        // acceptance-criteria], produces findings). One edge, one producing workflow.
        // Story 41-11 — 24 → 25: added the tech-debt-item-triage edge (consumes nothing typed,
        // produces triage-decision). The tech-debt-triage sweep produces nothing and has no row.
        // Story 41-17A — stays 25: the diff-review edge (consumes [acceptance-criteria, plan],
        // produces review) REPLACES the provisional code-review row, a 39-1 seed guess for a
        // workflow that produces no document. A swap, not a new edge.
        // Story 41-7 — 25 → 26: added the standup-synthesis edge (consumes [findings] — the previous
        // window's digest — and produces findings). One edge, one producing workflow.
        // Story 41-19 — 26 → 27: added the threat-model edge (consumes [plan, design], produces
        // threat-model). One edge, one producing workflow.
        DocumentTypeRegistry.WorkflowInterfaces.Should().HaveCount(27);
    }

    [Test]
    public void Every_workflow_definition_id_is_non_empty_kebab()
    {
        foreach (var iface in DocumentTypeRegistry.WorkflowInterfaces)
        {
            iface.WorkflowDefinitionId.Should().NotBeNullOrWhiteSpace();
            Kebab.IsMatch(iface.WorkflowDefinitionId)
                .Should().BeTrue($"'{iface.WorkflowDefinitionId}' must be kebab-case");
        }
    }

    [Test]
    public void Workflow_definition_ids_are_unique()
    {
        var ids = DocumentTypeRegistry.WorkflowInterfaces.Select(i => i.WorkflowDefinitionId).ToArray();
        ids.Should().OnlyHaveUniqueItems();
    }

    [Test]
    public void Every_declared_produces_key_is_registered_or_pending()
    {
        foreach (var iface in DocumentTypeRegistry.WorkflowInterfaces)
        {
            if (iface.Produces is not { } produced)
                continue;

            var isRegistered = IsRegistered(produced);
            var isPending = PendingImplementations.Contains(produced);

            (isRegistered || isPending).Should().BeTrue(
                $"workflow '{iface.WorkflowDefinitionId}' produces '{produced.ToWire()}', " +
                "which must either have a registered implementation or be listed in PendingImplementations");
        }
    }

    [Test]
    public void Pending_entry_is_not_already_registered()
    {
        // Ratchet: once a key is registered by 39-3/39-4, its stale PendingImplementations
        // entry must be removed. A pending-yet-registered key fails here.
        foreach (var key in PendingImplementations)
        {
            IsRegistered(key).Should().BeFalse(
                $"'{key.ToWire()}' is registered now — remove it from PendingImplementations");
        }
    }

    [Test]
    public void Seeded_declarations_are_provisional_except_reconciled_bindings()
    {
        // Story 39-12/39-13 (D9): edges backed by a real document-lifecycle binding are flipped
        // non-provisional — issue-decomposition (39-12) plus the four assessment-family edges
        // (research/ambiguity-scoring/clarifying-questions/design-proposal, 39-13). Every other
        // edge stays provisional until its own migration (39-14/15) reconciles it.
        var reconciled = new[]
        {
            "issue-decomposition",
            "research",
            "ambiguity-scoring",
            "clarifying-questions",
            "design-proposal",
            // Story 39-14 — the planning family: plan-generation (consumes decomposition,
            // produces plan) and plan-review (reader) are now backed by real bindings.
            "plan-generation",
            "plan-review",
            // Story 39-15 — the creation family: task-creation (consumes plan, produces plan)
            // and test-case-creation (consumes plan, produces test-spec) are now real bindings.
            "task-creation",
            "test-case-creation",
            // Story 39-15 — the debug-diagnosis binding produces a typed Diagnosis (real binding).
            "debug-diagnosis",
            // Story 39-15 — the triage family: triage-context-gathering (produces findings) and
            // triage-po-decision (consumes [findings], produces triage-decision) are now real bindings.
            "triage-context-gathering",
            "triage-po-decision",
            // Story 41-2 — the acceptance-criteria binding (consumes [clarification, findings],
            // produces acceptance-criteria) is a real document-lifecycle binding. This array is
            // BIDIRECTIONAL: everything listed must be !Provisional AND everything unlisted must
            // be Provisional, so a non-provisional seed row omitted here fails the build.
            "acceptance-criteria-authoring",
            // Story 41-9 — the ADR binding (consumes [design, findings], produces prose) is the
            // reference prose-on-lifecycle binding; real binding ⇒ non-provisional.
            "adr-authoring",
            // Story 41-3 — the backlog-prioritization binding (consumes [triage-decision,
            // findings] through bounded per-item reads, produces backlog-ordering) is a real
            // document-lifecycle binding ⇒ non-provisional. Omitting it here while the seed row
            // says Provisional=false fails the bidirectional half of this assertion.
            "backlog-prioritization",
            // Story 41-22 — the three incident stages are real document-lifecycle bindings.
            "incident-diagnosis",
            "incident-response-plan",
            "incident-postmortem",
            // Story 41-13 — the test-plan binding is a real document-lifecycle binding.
            "test-plan-authoring",
            // Story 41-14 — the exploratory charter is a real document-lifecycle binding.
            "exploratory-charter",
            // Story 41-19 — the threat model is a real document-lifecycle binding.
            "threat-model",
            "tech-debt-item-triage",
            // Story 41-17A — the diff review is a real document-lifecycle binding.
            "diff-review",
            // Story 41-7 — the standup digest is a real document-lifecycle binding.
            "standup-synthesis",
        };

        DocumentTypeRegistry.WorkflowInterfaces
            .Where(i => !reconciled.Contains(i.WorkflowDefinitionId))
            .Should().OnlyContain(i => i.Provisional);

        DocumentTypeRegistry.WorkflowInterfaces
            .Where(i => reconciled.Contains(i.WorkflowDefinitionId))
            .Should().OnlyContain(i => !i.Provisional,
                "edges backed by a real document-lifecycle binding (39-12/39-13 D9) are non-provisional");
    }

    private static bool IsRegistered(DocumentTypeKey key)
    {
        try
        {
            DocumentTypeRegistry.Resolve(key);
            return true;
        }
        catch (TammaError)
        {
            return false;
        }
    }
}
