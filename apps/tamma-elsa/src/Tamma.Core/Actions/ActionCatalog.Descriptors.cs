using Tamma.Api.Services.Agents;
using Tamma.Core.Audit;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Core.Actions;

// ─────────────────────────────────────────────────────────────────────────────
// THE DESCRIPTOR TABLE (Stories 43-2 AC10 + 43-3 AC3/AC5/AC7).
//
// One entry per catalogued member, enum-referenced (`AgentAction.Deploy.ToWire()`,
// never "deploy") so a renamed member is a COMPILE error — the RolePhaseMap
// posture. Sorted by namespace, then by owning-enum declaration order.
//
// GROUPS — the partition rule (43-3 D1): by KIND OF CONSEQUENCE AT COMPLETION.
// The four contested assignments carry inline comments with the rule applied and
// the rejected alternative (43-3 AC12/D5).
//
// LEVELS — Story 43-11 (the zone model, Amendment 3 + the 2026-08-01 caller-kind
// re-audit). Every DIAL-GOVERNED action (155 of the 197) carries an
// explicitly-chosen zone level in [1,100]: automated iff currentDial >= level.
// The 42 MACHINERY rows (all automation:* + all platform-task:* + the 5
// plumbing-only effects) are OFF the dial — IsMachinery = true (Story 43-13), the
// evaluator short-circuits them before the dial comparison, and their
// DefaultMinAutonomy is not-applicable (left at AutonomyDial.Min for a valid int;
// the level tests filter on !IsMachinery). No shipped descriptor carries
// AutonomyDial.AlwaysHuman any more (43-11 M6) — the four that did
// (design/sprint-plan/threat-model acceptances, mcp.tool.invoke) came onto real
// levels.
//
// D2 REVERSAL of 43-3's "never literals" rule: a zone level is written as a PLAIN
// INTEGER LITERAL (min: 45), NOT an AutonomyDial.* constant. 43-3's rule existed
// because 193 rows all meant "the floor, whatever the floor is" and a literal
// would not move with the dial. A level of 45 does NOT mean "the floor"; it means
// forty-five, and it must NOT move when Min moves. The exact per-action levels are
// pinned by ActionCatalogLevelTests (the reviewable 155-row table). Do not "fix"
// these back into AutonomyDial.Min. (Machinery rows keep AutonomyDial.Min because
// their value is inert, not because it is "the floor".)
// ─────────────────────────────────────────────────────────────────────────────
public static partial class ActionCatalog
{
    /// <summary>Shared declaration site for the agent-action plane (registry vocabulary; exempt from site uniqueness).</summary>
    private const string AgentSite = "Tamma.Core/Agents/AgentAction.cs via RolePhaseMap dispatch";

    /// <summary>Shared declaration site for the document-type plane (registry vocabulary; exempt from site uniqueness).</summary>
    private const string DocumentSite = "Tamma.Core/Documents/DocumentTypeRegistry.cs acceptance decision";

    private static ActionDescriptor Agent(
        AgentAction action, ActionGroup group, ActionRisk risk, string title, string summary,
        bool reversible = true, int min = AutonomyDial.Min) =>
        new(new ActionKey(ActionNamespace.AgentAction, action.ToWire()), group, risk, reversible,
            title, summary, min, AgentSite);

    private static ActionDescriptor Doc(
        DocumentTypeKey type, string title, string summary, int min = AutonomyDial.Min) =>
        new(new ActionKey(ActionNamespace.DocumentType, type.ToWire()), ActionGroup.ReviewAndAcceptance,
            ActionRisk.Mutating, Reversible: true, title, summary, min, DocumentSite);

    private static ActionDescriptor Tool(
        ToolAction tool, ActionGroup group, ActionRisk risk, string title, string summary, string site,
        bool reversible = true, int min = AutonomyDial.Min) =>
        new(new ActionKey(ActionNamespace.Tool, tool.ToWire()), group, risk, reversible,
            title, summary, min, site);

    private static ActionDescriptor Effect(
        ExternalEffect effect, ActionGroup group, ActionRisk risk, string title, string summary, string site,
        bool reversible = true, string? sensitive = null, bool enforceable = true,
        int min = AutonomyDial.Min, bool machinery = false) =>
        // `machinery` (Story 43-13): TRUE only for the 5 plumbing-only effects
        // in 43-11's machinery inventory — deterministic writes executing
        // decisions gated elsewhere. Every other effect is dial-governed.
        new(new ActionKey(ActionNamespace.Effect, effect.ToWire()), group, risk, reversible,
            title, summary, min, site, sensitive, EscalatableToHuman: true, Enforceable: enforceable,
            IsMachinery: machinery);

    private static ActionDescriptor Automation(
        BackgroundActor actor, ActionGroup group, ActionRisk risk, string title, string summary, string site,
        bool reversible = true, string? sensitive = null) =>
        // EscalatableToHuman is FALSE for the whole plane: a sweeper cannot
        // suspend for a person — Seam D (43-9) can only deny (pinned by
        // ActionDescriptorMetadataTests). IsMachinery is TRUE for the whole
        // plane (Story 43-13 / 43-11 Amendment 4): a background service is
        // deterministic machinery and never resolves through the dial.
        new(new ActionKey(ActionNamespace.Automation, actor.ToWire()), group, risk, reversible,
            title, summary, AutonomyDial.Min, site, sensitive, EscalatableToHuman: false,
            IsMachinery: true);

    private static ActionDescriptor Task(
        PlatformTaskKind kind, ActionRisk risk, string title, string summary, string site,
        bool reversible = true, string? sensitive = null) =>
        // IsMachinery is TRUE for the whole plane (Story 43-13): a task handler
        // executes an admin request (a human, never gated) or an external
        // system's webhook — the ACTION is the request, not the handler.
        new(new ActionKey(ActionNamespace.PlatformTask, kind.ToWire()), ActionGroup.PlatformAutomation,
            risk, reversible, title, summary, AutonomyDial.Min, site, sensitive,
            IsMachinery: true);

    private static IReadOnlyList<ActionDescriptor> BuildDescriptors() =>
        BuildDescriptors(ShellExecutionProfile.ShippedMinAutonomy);

    /// <summary>
    /// Story 42-10 (D4, D9) — the catalog-build seam that makes the shell/process.spawn
    /// shipped level a PROFILE input. The public parameterless overload reads
    /// <see cref="ShellExecutionProfile.ShippedMinAutonomy"/> (80 unsandboxed / 40
    /// sandboxed); this overload lets the 43-11 level-table test exercise BOTH arms
    /// in one run without touching the static profile ambient.
    /// </summary>
    internal static IReadOnlyList<ActionDescriptor> BuildDescriptors(int shellShippedLevel) => new[]
    {
        // ── agent-action (96) — AgentAction.cs declaration order (80 + the 16
        //    Epic 41 tokens, Story 41-1a; groups follow the 43-3 partition rule
        //    exactly as the incumbent 80 do, MinAutonomy = Min per the
        //    behaviour-preserving rule) ─────────────────────────────────────────

        Agent(AgentAction.ContextScan, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Context scan", "Scan the repository and issue context to build understanding before work starts.", min: 5),
        Agent(AgentAction.TriageIntake, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Triage intake", "Classify and route an incoming issue. NOTE: ships at Min despite the live AlwaysEscalate entry (TriageBindingHelper) — the floor comes from the legacy surface via 43-5's max() composition, and duplicating it as a catalog default would make deleting the legacy entry fail to lower the threshold (43-3 D7; see 43-5's ShippedTriageDefault_StillEscalates).", min: 5),
        Agent(AgentAction.ClarifyRequirements, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Clarify requirements", "Formulate clarification questions for ambiguous requirements.", min: 5),
        Agent(AgentAction.PlanScope, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Plan scope", "Define what is in and out of scope; produces ordering, not a binding artifact.", min: 5),
        Agent(AgentAction.DefineAcceptanceCriteria, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Define acceptance criteria", "Derive testable acceptance criteria from requirements.", min: 5),
        Agent(AgentAction.PrioritizeBacklog, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Prioritize backlog", "Order backlog items by value and risk.", min: 5),
        Agent(AgentAction.PlanRoadmap, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Plan roadmap", "Lay out delivery sequencing across epics; ordering/analysis, not a binding plan (43-3 D5.3).", min: 5),
        Agent(AgentAction.SummarizeStakeholder, ActionGroup.Docs, ActionRisk.Mutating, "Stakeholder summary", "Write a stakeholder-facing summary of work already done.", min: 15),
        Agent(AgentAction.ReviewAcceptance, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Acceptance review", "Decide whether delivered work meets its acceptance criteria.", min: 40),
        Agent(AgentAction.ReviewScope, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Scope review", "Verdict on whether proposed scope matches the request.", min: 40),
        Agent(AgentAction.GenerateAssessmentQuestions, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Generate assessment questions", "Produce questions that probe understanding of an issue.", min: 5),
        Agent(AgentAction.AnalyzeAssessmentResponse, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Analyze assessment response", "Evaluate a human's answers to assessment questions.", min: 5),
        Agent(AgentAction.Research, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Research", "Investigate approaches, libraries and prior art.", min: 5),
        Agent(AgentAction.ScoreAmbiguity, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Score ambiguity", "Quantify how ambiguous a request is for escalation routing.", min: 5),
        Agent(AgentAction.IncorporateAnswers, ActionGroup.Authoring, ActionRisk.Mutating, "Incorporate answers", "Fold clarification answers back into the binding requirement artifact.", min: 25),

        Agent(AgentAction.TriageTechnical, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Technical triage", "Assess technical shape and routing of an issue.", min: 5),
        Agent(AgentAction.PlanSystemDesign, ActionGroup.Authoring, ActionRisk.Mutating, "System design", "Produce the system design others build against (binding artifact — 43-3 D5.3).", min: 25),
        Agent(AgentAction.DesignApiContract, ActionGroup.Authoring, ActionRisk.Mutating, "API contract design", "Author an API contract others implement against.", min: 25),
        Agent(AgentAction.DesignDataModel, ActionGroup.Authoring, ActionRisk.Mutating, "Data model design", "Author the data model others build against.", min: 25),
        Agent(AgentAction.DesignIntegration, ActionGroup.Authoring, ActionRisk.Mutating, "Integration design", "Author the integration design between components/systems.", min: 25),
        Agent(AgentAction.PlanMigrationStrategy, ActionGroup.Authoring, ActionRisk.Mutating, "Migration strategy", "Author the migration plan others execute (binding — 43-3 D5.3).", min: 25),
        Agent(AgentAction.WriteAdr, ActionGroup.Docs, ActionRisk.Mutating, "Write ADR", "Record an architecture decision already made.", min: 15),
        Agent(AgentAction.PlanReview, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Plan review", "Review verdict on an implementation plan.", min: 40),
        Agent(AgentAction.CodeReviewArchitecture, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Architecture code review", "Architecture-focused review verdict on a change.", min: 40),
        Agent(AgentAction.AssessTechnicalRisk, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Assess technical risk", "Estimate the technical risk of a proposed change.", min: 5),
        Agent(AgentAction.ProposeDesign, ActionGroup.Authoring, ActionRisk.Mutating, "Propose design", "Author a design proposal (the artifact the human-pinned design acceptance decides on).", min: 25),
        // Story 41-1a — 41-11: classify/route debt items, produces understanding, like triage-technical.
        Agent(AgentAction.TriageTechDebt, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Triage tech debt", "Classify and prioritise accumulated technical debt and standing risks.", min: 5),
        // Story 41-1a — 41-10: the Design document others build against (binding artifact — 43-3 D5.3, like design-api-contract).
        Agent(AgentAction.DesignSystem, ActionGroup.Authoring, ActionRisk.Mutating, "System design document", "Author the full system-design document (API contract, data model, integration points) others build against.", min: 25),

        Agent(AgentAction.CreateTasks, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Create tasks", "Break work into ordered tasks; ordering, not a binding artifact.", min: 5),
        Agent(AgentAction.PlanImplementation, ActionGroup.Authoring, ActionRisk.Mutating, "Implementation plan", "Author the implementation plan the developer codes to (binding — 43-3 D5.3).", min: 25),
        Agent(AgentAction.CodeReview, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Code review", "General review verdict on a change.", min: 40),
        Agent(AgentAction.PlanRefactor, ActionGroup.Authoring, ActionRisk.Mutating, "Refactor plan", "Author the refactoring plan others execute (binding — 43-3 D5.3).", min: 25),
        Agent(AgentAction.DebugRootcause, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Root-cause analysis", "Analyze a defect to its root cause; produces understanding.", min: 5),
        Agent(AgentAction.SummarizeTechnical, ActionGroup.Docs, ActionRisk.Mutating, "Technical summary", "Write a technical summary of work already done.", min: 15),
        Agent(AgentAction.ResolveBlocker, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Resolve blocker", "Work out how to clear a blocking condition.", min: 5),
        Agent(AgentAction.MentorFeedback, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Mentor feedback", "Mentoring review feedback on a contributor's work.", min: 40),
        Agent(AgentAction.DecomposeIssue, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Decompose issue", "Split an issue into smaller workable pieces.", min: 5),
        // Story 41-1a — 41-17: classify/route open PRs, produces routing, like triage-defect.
        Agent(AgentAction.TriagePr, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Triage pull request", "Classify, prioritise and route an open pull request in the review queue.", min: 5),

        Agent(AgentAction.PlanFix, ActionGroup.Authoring, ActionRisk.Mutating, "Fix plan", "Author the fix plan the developer codes to (binding — 43-3 D5.3).", min: 25),
        Agent(AgentAction.PlanDebugging, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Debugging plan", "Order the debugging investigation; analysis, not a binding artifact (43-3 D5.3).", min: 5),
        Agent(AgentAction.ImplementFeature, ActionGroup.Authoring, ActionRisk.Mutating, "Implement feature", "Write the code for a feature.", min: 25),
        Agent(AgentAction.ImplementFix, ActionGroup.Authoring, ActionRisk.Mutating, "Implement fix", "Write the code for a fix.", min: 25),
        // 43-3 D5.2 — write-tests → authoring, not ci-and-test: ci-and-test is
        // EXECUTING tests; writing test code is authoring code. Rejected: a single
        // "testing" group fusing low-risk execution with code authorship.
        Agent(AgentAction.WriteTests, ActionGroup.Authoring, ActionRisk.Mutating, "Write tests", "Author test code for a change (authoring, not test execution — 43-3 D5.2).", min: 25),
        Agent(AgentAction.Refactor, ActionGroup.Authoring, ActionRisk.Mutating, "Refactor", "Restructure code without changing behaviour.", min: 25),
        Agent(AgentAction.Debug, ActionGroup.Authoring, ActionRisk.Mutating, "Debug", "Instrument, reproduce and fix through code changes.", min: 30),
        Agent(AgentAction.AddressReviewComments, ActionGroup.Authoring, ActionRisk.Mutating, "Address review comments", "Apply code changes answering review feedback.", min: 25),
        // add-logging — writes logging code and a test on a Tamma branch (authoring zone);
        // the data check and the human merge come before anything reaches production.
        Agent(AgentAction.AddObservability, ActionGroup.Authoring, ActionRisk.Mutating, "Add observability", "Add structured logging, a trace span or a metric where debugging found a gap.", min: 25),
        // dependency-updates and ci-health — code on a Tamma branch; a person merges the pull request.
        Agent(AgentAction.UpdateDependencies, ActionGroup.Authoring, ActionRisk.Mutating, "Update dependencies", "Apply the approved dependency updates on a branch, group by group.", min: 25),
        Agent(AgentAction.RevertChange, ActionGroup.Authoring, ActionRisk.Mutating, "Revert a change", "Undo one named change on a branch and run the checks.", min: 25),
        Agent(AgentAction.ResolveConflicts, ActionGroup.Authoring, ActionRisk.Mutating, "Resolve merge conflicts", "Resolve conflicts after merging the base branch into a Tamma branch.", min: 25),
        // user-data-access — real user data in staging/prod, after a person approves (effect:user-data.access). Level 90: top zone; the flow waits for a person whatever the dial.
        Agent(AgentAction.AccessUserData, ActionGroup.CommandExecution, ActionRisk.Mutating, "Access user data", "Use approved, scoped, short-lived access to real user data through the project's own access path; reports counts only.", reversible: false, min: 90),
        // db flow — the agent work of a database step. The environment gate is on the
        // effect:db.* keys; these cells say who does the work.
        Agent(AgentAction.QueryData, ActionGroup.CommandExecution, ActionRisk.Command, "Run a database step", "Read, dry-run, run a checked write or apply migrations on a project's database from its runner (the environment gate is effect:db.*).", min: 40),
        Agent(AgentAction.WriteMigration, ActionGroup.Authoring, ActionRisk.Mutating, "Write a migration", "Write a migration with its down step in the project's migration tool and test it on a throwaway database.", min: 25),
        Agent(AgentAction.ReviewMigration, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Migration data-loss review", "Verdict on whether a migration can lose data or break a running app.", min: 40),
        // Story 41-17A — the diff-review producer.
        Agent(AgentAction.ReviewDiff, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Diff review", "Review of a diff as a typed Review document (decision, issues, fixes).", min: 40),
        Agent(AgentAction.SelfReview, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Self review", "The author's own pre-submission review verdict.", min: 40),
        Agent(AgentAction.ReviewFeasibility, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Feasibility review", "Verdict on whether a plan is feasible as written.", min: 40),
        Agent(AgentAction.TriageContextScan, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Triage context scan", "The Findings-producing triage context scan (document contract; Story 39-15 D5).", min: 5),

        Agent(AgentAction.PlanTestStrategy, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Test strategy", "Decide the testing approach; ordering/analysis, not a binding artifact (43-3 D5.3).", min: 5),
        Agent(AgentAction.WriteTestCases, ActionGroup.Authoring, ActionRisk.Mutating, "Write test cases", "Author test-case code/specs (authoring — 43-3 D5.2).", min: 25),
        Agent(AgentAction.WriteRegressionTest, ActionGroup.Authoring, ActionRisk.Mutating, "Write regression test", "Author a regression test pinning a fixed defect (authoring — 43-3 D5.2).", min: 25),
        // debug-without-data — commits fake fixtures built from a data shape (never prod values). Level 25: write code on a branch.
        Agent(AgentAction.GenerateTestData, ActionGroup.Authoring, ActionRisk.Mutating, "Generate test data", "Build fake fixtures from a data shape and replay a failure locally; never copies prod values.", min: 25),
        Agent(AgentAction.QuarantineTest, ActionGroup.Authoring, ActionRisk.Mutating, "Quarantine a flaky test", "Skip one flaky test on a branch, with a link to its issue.", min: 25),
        Agent(AgentAction.ExploratoryTest, ActionGroup.CiAndTest, ActionRisk.Command, "Exploratory test", "Execute exploratory testing against the system (executing, not writing tests).", min: 30),
        // desktop-coding verify — runs the project's own commands and the change itself; reads logs, traces and data.
        Agent(AgentAction.VerifyChange, ActionGroup.CiAndTest, ActionRisk.Command, "Verify change", "Run the change and check its real output, logs, traces and data, not only the tests.", min: 30),
        Agent(AgentAction.VerifyAcceptance, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Verify acceptance", "Verify delivered work against its acceptance criteria.", min: 40),
        Agent(AgentAction.CodeReviewCoverage, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Coverage review", "Coverage-focused review verdict on a change.", min: 40),
        Agent(AgentAction.TriageDefect, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Triage defect", "Classify and route a reported defect.", min: 5),
        Agent(AgentAction.ReviewTestability, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Testability review", "Verdict on whether a design/plan is testable.", min: 40),
        // Story 41-1a — 41-16: classify failures (regression|flaky|environmental); analysis, not test authoring.
        Agent(AgentAction.ManageRegression, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Manage regressions", "Mine CI/DCB history for repeated and flaky failures and triage each suspect test.", min: 5),

        Agent(AgentAction.ThreatModel, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Threat model", "Model threats against a design; produces understanding.", min: 5),
        Agent(AgentAction.PlanReviewSecurity, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Security plan review", "Security-focused review verdict on a plan.", min: 40),
        Agent(AgentAction.CodeReviewSecurity, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Security code review", "Security-focused review verdict on a change.", min: 40),
        Agent(AgentAction.AssessVulnerability, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Assess vulnerability", "Assess the impact and exploitability of a vulnerability.", min: 5),
        // audit-dependencies stays in planning-and-analysis: it touches no secret
        // material (contrast audit-secrets, 43-3 D5.4).
        Agent(AgentAction.AuditDependencies, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Audit dependencies", "Audit third-party dependencies for risk; no secret material involved.", min: 5),
        // 43-3 D5.4 — audit-secrets → secrets, not planning-and-analysis: for the
        // secrets group the SUBJECT dominates the verb — the group exists so an
        // admin can gate everything touching secret material in one move.
        // Rejected: planning-and-analysis by verb-consistency with audit-*/assess-*.
        Agent(AgentAction.AuditSecrets, ActionGroup.Secrets, ActionRisk.ReadOnly, "Audit secrets", "Audit secret handling and exposure (in the secrets group: subject dominates verb — 43-3 D5.4).", min: 10),
        Agent(AgentAction.ReviewCompliance, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Compliance review", "Compliance-focused review verdict.", min: 40),
        Agent(AgentAction.AnalyzeSecurityIncident, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Analyze security incident", "Analyze a security incident; produces understanding.", min: 5),

        Agent(AgentAction.PlanDeployment, ActionGroup.DeployControl, ActionRisk.ReadOnly, "Deployment plan", "Plan a deployment (deploy-control: subject matter dominates — 43-3 D5.3).", min: 5),
        // 43-3 D5.1 — implement-infrastructure → authoring, not deploy-control:
        // the rule is consequence AT COMPLETION — IaC written into a branch has
        // code-write consequence; the production consequence arrives at deploy,
        // which is separately gated. Rejected: deploy-control on intent. THE
        // ASSIGNMENT MOST LIKELY TO BE OVERRULED — an admin raising deploy-control
        // to AlwaysHuman has NOT gated Terraform edits (both group descriptions
        // say so).
        Agent(AgentAction.ImplementInfrastructure, ActionGroup.Authoring, ActionRisk.Mutating, "Implement infrastructure", "Author infrastructure-as-code changes (authoring, not deploy-control — 43-3 D5.1).", min: 25),
        // hosting — like implement-infrastructure: code on a branch; nothing reaches an environment here.
        Agent(AgentAction.ImplementHosting, ActionGroup.Authoring, ActionRisk.Mutating, "Implement hosting", "Write the approved hosting plan as code, and the project's hosting record.", min: 25),
        Agent(AgentAction.ConfigureCicd, ActionGroup.DeployControl, ActionRisk.Mutating, "Configure CI/CD", "Change CI/CD pipeline configuration.", min: 50),
        // Story 43-12 AC7 — agent-action:deploy / :rollback STAY (they are
        // RolePhaseMap prompt-taxonomy cells, not effect seams; retiring them would
        // break the role/action taxonomy for no governance gain). Pinned at 90 / 95
        // (= the worst per-env targets). Enforcement keys on the per-environment
        // effect:deploy.* keys (dev 70 / qa 75 / staging 85 / prod 90) and
        // effect:deploy.rollback — not on these agent-action cells.
        Agent(AgentAction.Deploy, ActionGroup.DeployControl, ActionRisk.Destructive, "Deploy", "Deploy to an environment (the work phase; enforcement is on the per-environment effect:deploy.* keys — prod is effect:deploy.prod).", reversible: false, min: 90),
        Agent(AgentAction.Rollback, ActionGroup.DeployControl, ActionRisk.Destructive, "Rollback", "Roll an environment back (the work phase; the prod branch is effect:deploy.rollback).", reversible: false, min: 95),
        // prod-logging-setup — writes a plan document only; implementing and deploying it are
        // gated separately (implement-infrastructure, effect:observability.setup, deploy.prod).
        Agent(AgentAction.PlanObservability, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Observability plan", "Plan production logs, traces, metrics, redaction, retention, alerts and dashboards.", min: 5),
        // hosting — read-only: secret names in the project's store, then DNS, TLS and health.
        Agent(AgentAction.CheckHosting, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Check hosting", "Check a project's hosting: secrets by name, then DNS, TLS and health. Changes nothing.", min: 5),
        Agent(AgentAction.MonitorHealth, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Monitor health", "Observe system health signals.", min: 5),
        Agent(AgentAction.DiagnoseIncident, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Diagnose incident", "Diagnose a production incident; produces understanding.", min: 5),
        Agent(AgentAction.PlanIncidentResponse, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Incident response plan", "Order the incident response; analysis, not a binding artifact (43-3 D5.3).", min: 5),
        Agent(AgentAction.WritePostmortem, ActionGroup.Docs, ActionRisk.Mutating, "Write postmortem", "Write the postmortem for a resolved incident.", min: 15),
        Agent(AgentAction.AssessCapacity, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Assess capacity", "Assess capacity and scaling headroom.", min: 5),
        Agent(AgentAction.ReviewOperability, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Operability review", "Verdict on operational readiness.", min: 40),
        // Story 41-1a — 41-22: root-cause an incident to a Diagnosis; produces understanding, like debug-rootcause.
        Agent(AgentAction.IncidentRootcause, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Incident root cause", "Analyze an operational incident to its root cause (produces a Diagnosis; diagnose-incident stays the triage-panel lens).", min: 5),
        // debug-by-environment — reads logs, metrics and traces (redacted in prod); a read-only runner task. Level 5: read-only analysis.
        Agent(AgentAction.CollectTelemetry, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Collect telemetry", "Read an environment's logs, metrics and traces around a symptom (redacted in prod); changes nothing.", min: 5),
        Agent(AgentAction.CheckProjectSetup, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Check project setup", "Report whether the project runs CI on pull requests and whether its .gitignore covers its stack; changes nothing.", min: 5),
        Agent(AgentAction.DiagnoseCiFailure, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Diagnose a CI failure", "Find why CI failed on the default branch and which commit did it; changes nothing.", min: 5),
        // server-access — a shell session on a server through the project's own access path (gate: effect:shell.open). Level 80: unbounded execution zone, like tool:shell_execute unsandboxed.
        Agent(AgentAction.AccessServer, ActionGroup.CommandExecution, ActionRisk.Command, "Access a server", "Use a short shell session on a server through the project's own access path; read-only on staging and prod.", reversible: false, min: 80),

        Agent(AgentAction.SummarizeChanges, ActionGroup.Docs, ActionRisk.Mutating, "Summarize changes", "Write a change summary for an audience.", min: 15),
        Agent(AgentAction.WriteUserDocs, ActionGroup.Docs, ActionRisk.Mutating, "Write user docs", "Write end-user documentation.", min: 15),
        Agent(AgentAction.WriteApiDocs, ActionGroup.Docs, ActionRisk.Mutating, "Write API docs", "Write API documentation.", min: 15),
        Agent(AgentAction.WriteReleaseNotes, ActionGroup.Docs, ActionRisk.Mutating, "Write release notes", "Write release notes for a shipped version.", min: 15),
        Agent(AgentAction.WriteRunbook, ActionGroup.Docs, ActionRisk.Mutating, "Write runbook", "Write an operational runbook.", min: 15),
        Agent(AgentAction.UpdateChangelog, ActionGroup.Docs, ActionRisk.Mutating, "Update changelog", "Update the changelog.", min: 15),
        Agent(AgentAction.ReviewDocs, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Docs review", "Review verdict on documentation.", min: 40),
        Agent(AgentAction.ReviewProse, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Prose review", "Review of a prose document (decision record, report, runbook, release notes).", min: 40),

        // scrum_master (Story 41-1a)
        // plan-sprint → authoring: the SprintPlan is the commitment the team executes
        // against (binding — 43-3 D5.3, like plan-implementation; contrast plan-roadmap).
        Agent(AgentAction.PlanSprint, ActionGroup.Authoring, ActionRisk.Mutating, "Plan sprint", "Author the sprint commitment (capacity-bounded scope, owners, estimates) the team executes against.", min: 25),
        // synthesize-standup → docs: a digest of work already done, like summarize-technical.
        Agent(AgentAction.SynthesizeStandup, ActionGroup.Docs, ActionRisk.Mutating, "Synthesize standup", "Write the daily standup digest (what moved, what's blocked, what's at risk) from the event stream.", min: 15),
        // facilitate-retro → planning-and-analysis: retro findings are analysis of what
        // happened, producing understanding (a Findings document), not a binding artifact.
        Agent(AgentAction.FacilitateRetro, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Facilitate retrospective", "Assemble retrospective findings (went well / didn't / action items) from a sprint's history.", min: 5),
        // track-impediments → planning-and-analysis: impediment surfacing/routing, like resolve-blocker.
        Agent(AgentAction.TrackImpediments, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Track impediments", "Surface, classify and route standing impediments and blockers.", min: 5),
        // write-retro-narrative → docs: prose narrative of a retro already held (41-8 Phase B lockstep), like write-postmortem.
        Agent(AgentAction.WriteRetroNarrative, ActionGroup.Docs, ActionRisk.Mutating, "Write retro narrative", "Write the prose retrospective narrative for a completed sprint retro.", min: 15),

        // project_manager (Story 41-1a)
        // report-status → docs: a stakeholder-facing report of work already done, like summarize-stakeholder.
        Agent(AgentAction.ReportStatus, ActionGroup.Docs, ActionRisk.Mutating, "Report status", "Write an audience-tagged status report of progress against commitments.", min: 15),
        // coordinate-release → planning-and-analysis: cross-team sequencing/ordering, not
        // pipeline control — deploy-control gates pipeline/production actions, which this is not.
        Agent(AgentAction.CoordinateRelease, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Coordinate release", "Sequence a release across teams: readiness, sign-offs, timeline and communications.", min: 5),

        // ux_designer (Story 41-1a)
        // draft-user-flow / author-ui-spec → authoring: the UxSpec is the artifact
        // implementation builds against (binding — 43-3 D5.3).
        Agent(AgentAction.DraftUserFlow, ActionGroup.Authoring, ActionRisk.Mutating, "Draft user flow", "Author the user flows (screens, states, transitions) for a feature.", min: 25),
        Agent(AgentAction.AuthorUiSpec, ActionGroup.Authoring, ActionRisk.Mutating, "Author UI spec", "Author the structured UI specification implementation builds against.", min: 25),
        // review-design → review-and-acceptance: a review verdict, like review-docs.
        Agent(AgentAction.ReviewDesign, ActionGroup.ReviewAndAcceptance, ActionRisk.Mutating, "Design review", "Review verdict on a UX/design artifact against usability heuristics.", min: 40),
        // audit-accessibility → planning-and-analysis: an audit producing findings with
        // no secret material, like audit-dependencies (contrast audit-secrets, 43-3 D5.4).
        Agent(AgentAction.AuditAccessibility, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Audit accessibility", "Audit a spec or shipped UI against accessibility standards; no secret material involved.", min: 5),

        // ── document-type (17) — all review-and-acceptance (43-3 AC4): they are
        //    acceptance decisions by construction (16 + prose, Story 41-1c) ────

        Doc(DocumentTypeKey.Findings, "Findings acceptance", "Accept/route a findings document.", min: 40),
        Doc(DocumentTypeKey.AmbiguityAssessment, "Ambiguity assessment acceptance", "Accept/route an ambiguity assessment.", min: 40),
        Doc(DocumentTypeKey.Clarification, "Clarification acceptance", "Accept/route a clarification document.", min: 40),
        Doc(DocumentTypeKey.Decomposition, "Decomposition acceptance", "Accept/route a decomposition document.", min: 40),
        Doc(DocumentTypeKey.Plan, "Plan acceptance", "Accept/route a plan document (ships panel SELECTION — a multi-reviewer roster, not a human acceptor; stays Min per 43-3 C2).", min: 45),
        // THE one-member AlwaysHuman set (43-3 D4/AC8): AcceptanceDefaults.For(Design)
        // ships AcceptorRequirement.Human — the ONLY production occurrence. Pinned
        // against the real switch by DesignDocumentType_MatchesAcceptanceDefaults.
        Doc(DocumentTypeKey.Design, "Design acceptance", "Accept a design proposal — binding-doc acceptance zone (45). A person accepts while the dial is below 45; the human floor is DERIVED (Story 43-16), not stored.", min: 45),
        Doc(DocumentTypeKey.Review, "Review acceptance", "Accept/route a review document (panel selection, not a human acceptor; stays Min per 43-3 C2).", min: 45),
        Doc(DocumentTypeKey.TriageDecision, "Triage decision acceptance", "Accept/route a triage decision document.", min: 40),
        Doc(DocumentTypeKey.Diagnosis, "Diagnosis acceptance", "Accept/route a diagnosis document.", min: 40),
        Doc(DocumentTypeKey.TestSpec, "Test spec acceptance", "Accept/route a test specification document.", min: 40),
        // Story 41-1b — the six Epic 41 types (document-type plane 10 -> 16).
        // MinAutonomy follows AcceptanceDefaults.For (the 43-3 D4 derivation, read
        // by DesignDocumentType_MatchesAcceptanceDefaults): sprint-plan and
        // threat-model ship AcceptorRequirement.Human, so they are AlwaysHuman;
        // the other four ship Min.
        Doc(DocumentTypeKey.AcceptanceCriteria, "Acceptance criteria acceptance", "Accept/route an acceptance-criteria document (panel selection, not a human acceptor; ships Min per 43-3 C2).", min: 45),
        Doc(DocumentTypeKey.BacklogOrdering, "Backlog ordering acceptance", "Accept/route a backlog-ordering document (product_owner reviewer; no human acceptor).", min: 40),
        Doc(DocumentTypeKey.SprintPlan, "Sprint plan acceptance", "Accept a sprint plan — level 95 (product owner 2026-08-03: sprint acceptance stays human until a near-max dial). The human floor is DERIVED (Story 43-16), not stored.", min: 95),
        Doc(DocumentTypeKey.TestPlan, "Test plan acceptance", "Accept/route a test-plan document (tester reviewer; no human acceptor).", min: 40),
        Doc(DocumentTypeKey.ThreatModel, "Threat model acceptance", "Accept a threat model — binding-doc acceptance zone (45). A person accepts while the dial is below 45; the human floor is DERIVED (Story 43-16), not stored.", min: 45),
        Doc(DocumentTypeKey.UxSpec, "UX spec acceptance", "Accept/route a ux-spec document (panel selection, not a human acceptor; ships Min per 43-3 C2).", min: 45),
        // Story 41-1c — prose (document-type plane 16 -> 17): one type for the
        // whole prose family (ADR, postmortem, release notes, changelog, docs,
        // runbook, roadmap, status update, retro narrative). MinAutonomy follows
        // AcceptanceDefaults.For (43-3 D4): a single tech_writer reviewer, no
        // human acceptor, so it ships Min.
        Doc(DocumentTypeKey.Prose, "Prose document acceptance", "Accept/route a prose document (tech_writer reviewer; audience-tagged free markdown, no human acceptor).", min: 40),

        // ── tool (8) ─────────────────────────────────────────────────────────

        Tool(ToolAction.FileRead, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read file", "Read a file in the workspace.",
            "Tamma.Activities.LlmCall.Tools.FileReadTool", min: 5),
        Tool(ToolAction.FileWrite, ActionGroup.CodeWrite, ActionRisk.Mutating, "Write file", "Write a file in the workspace (single undifferentiated member — no per-path selector; known bypass surface).",
            "Tamma.Activities.LlmCall.Tools.FileWriteTool", min: 25),
        Tool(ToolAction.SearchCode, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Search code", "Search code in the workspace.",
            "Tamma.Activities.LlmCall.Tools.SearchCodeTool", min: 5),
        // Story 42-10 (AC3, D4) — profile-dependent: 80 unsandboxed / 40 sandboxed.
        // The value is a catalog-build INPUT (max() cannot lower a shipped level), and
        // process.spawn below shares it (same executor).
        Tool(ToolAction.ShellExecute, ActionGroup.CommandExecution, ActionRisk.Command, "Execute shell command", "Run a shell command in the workspace (known bypass: can reach any governed route by curl; the sandboxed profile blocks egress and confines CWD, earning the lower level).",
            "Tamma.Activities.LlmCall.Tools.ShellExecuteTool", reversible: false, min: shellShippedLevel),
        Tool(ToolAction.RunTests, ActionGroup.CiAndTest, ActionRisk.Command, "Run tests", "Execute the test suite in the workspace.",
            "Tamma.Activities.LlmCall.Tools.RunTestsTool", min: 30),
        Tool(ToolAction.GetAcceptanceRules, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read acceptance rules", "Read the resolved acceptance policy (principal-bound, per-session tool; deliberately not DI-registered — Story 39-5 D6).",
            "Tamma.Api.Services.AcceptanceRules.GetAcceptanceRulesTool", min: 5),
        // KNOWN HOLE (recorded 2026-07-29, 43-4 review — same candid family as
        // the file_write/shell_execute disclosures above): the read/write split
        // grades by SUBCOMMAND ONLY, while the call's args are screened only
        // for shell metacharacters, never for semantics. A read-graded call can
        // therefore still mutate: {"subcommand":"log","args":"--output=FILE"}
        // writes a file into the workspace; "branch -D x" deletes local refs
        // ("fetch"/"branch" are deliberately graded Read by the local-refs
        // rationale in GitSubcommand.cs:60-64). Harmless while both members
        // ship at Min; MUST be revisited the moment tool:git_operations.write
        // is human-gated — at that point the Read grade is a bypass of the
        // gate, not a nuance.
        Tool(ToolAction.GitOperationsRead, ActionGroup.SourceControlRead, ActionRisk.ReadOnly, "Git read operations", "Read-graded git subcommands (status/diff/log/show/rev-parse/ls-files/fetch/branch). Known hole: grading is subcommand-only — args can still mutate (log --output=FILE writes; branch -D deletes local refs); revisit when git_operations.write is human-gated.",
            "Tamma.Activities.LlmCall.Tools.GitOperationsTool (read-graded GitSubcommand members)", min: 5),
        Tool(ToolAction.GitOperationsWrite, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Git write operations", "Write-graded git subcommands (add/commit/push/checkout/stash/pull) — includes push.",
            "Tamma.Activities.LlmCall.Tools.GitOperationsTool (write-graded GitSubcommand members)", min: 25),
        // Story 39-17 — Orchestrator Agent closed, typed, principal-scoped tools.
        Tool(ToolAction.GitRead, ActionGroup.SourceControlRead, ActionRisk.ReadOnly, "Orchestrator git read", "Read repository metadata, branches, pull requests, and CI checks via IPlatformResolver (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.GitReadTool", min: 5),
        Tool(ToolAction.EventStoreQuery, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Query DCB event store", "Query tenant-scoped DCB domain events by type, tags, and time range (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.EventStoreQueryTool", min: 5),
        Tool(ToolAction.LogSearch, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Search workflow logs", "Search tenant-scoped workflow execution logs and recent diagnostics (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.LogSearchTool", min: 5),
        Tool(ToolAction.WorkflowControl, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Control workflows", "Inspect, dispatch, resume, or cancel tenant-scoped Elsa workflow instances via allowlisted verbs (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.WorkflowControlTool", min: 50),
        Tool(ToolAction.DocumentGet, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read document envelope", "Fetch a tenant-scoped document envelope by documentId, enforcing repo-access attenuation when serving a user (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.DocumentGetTool", min: 5),
        Tool(ToolAction.DocumentLineage, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read document lineage", "Assemble bounded parent/child lineage around a tenant-scoped documentId (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.DocumentLineageTool", min: 5),
        Tool(ToolAction.KbSearch, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Search knowledge base", "Search the tenant knowledge base; fails closed until Story 39-21 lands the KB backend (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.KbSearchTool", min: 5),
        Tool(ToolAction.RagQuery, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Query semantic index", "Query the tenant RAG vector index; fails closed until Story 39-21 lands the RAG backend (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.RagQueryTool", min: 5),
        Tool(ToolAction.IssueRead, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read issue", "Read an issue or issue list from the configured platform driver, enforcing repo-access attenuation when serving a user (principal-scoped orchestrator tool — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.Tools.IssueReadTool", min: 5),

        // ── effect (59) — 48 + 11 (Story 31-13: 7 PR ops + 4 issue callbacks) ─

        // The five `machinery: true` effects below are 43-11's "effects fired
        // only by plumbing" (Story 43-13): automatic event flushes, the
        // deterministic persist of what the LLM authored, lifecycle mechanics,
        // and the system's own reveal-token exchange. Gating any of them gates
        // bookkeeping, not a decision.
        Effect(ExternalEffect.EngineEventsAppend, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Append domain events", "Engine appends DCB events through the mediation seam.",
            "POST /api/engine/events — EngineEndpoints.AppendEvents", reversible: false, machinery: true),
        Effect(ExternalEffect.EnginePlatformEventsAppend, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Append platform events", "Engine appends platform events through the mediation seam.",
            "POST /api/engine/platform-events — EngineEndpoints.AppendPlatformEvents", reversible: false, machinery: true),
        Effect(ExternalEffect.EngineDocumentPersist, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Persist document", "Engine persists a document envelope through the mediation seam.",
            "POST /api/engine/documents — DocumentEndpoints.PersistFromEngine", machinery: true),
        // SiteKey carries the ROUTE CONSTRAINT `{documentId:guid}`, corrected
        // 2026-07-30 (Story 43-8 AC1 step 3, carve-out §A1 #2). The live pattern is
        // `engine.MapPost("/documents/{documentId:guid}/status", …)`; 43-8's binding
        // sweep compares RoutePartOf(SiteKey) with the endpoint's RawText ORDINALLY
        // and does not strip constraints, so the prettified "{documentId}" would have
        // been rejected the moment the route was bound — the same class of defect as
        // the six tracker SiteKeys corrected in wave 4 (adversarial review MODERATE-5).
        Effect(ExternalEffect.EngineDocumentSetStatus, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set document status", "Engine transitions a document's lifecycle status.",
            "POST /api/engine/documents/{documentId:guid}/status — DocumentEndpoints.SetStatusFromEngine", machinery: true),
        // Every other engine outbox message (a task assignment, guidance, an agent question) still
        // needs its level.
        Effect(ExternalEffect.EngineChannelOutboxEnqueue, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Enqueue channel message", "Engine enqueues an outbound channel message.",
            "POST /api/engine/channel/outbox — ChannelEndpoints.EnqueueFromEngine", min: 75),
        // Review of #758: an acceptance request has its own route, and that route accepts nothing
        // else. Sending it asks the Orchestrator for a decision; it takes no action. The decision is
        // governed where it is made, by the Orchestrator's acceptance guardrails, so gating the ask
        // would only stop the question being asked: under the general outbox level (75, above the
        // shipped dial of 70) every default tenant's acceptance request was refused with 409 and
        // escalated as undelivered. Machinery, so no dial blocks it; the admin's enabled=false
        // off-switch still applies.
        Effect(ExternalEffect.EngineAcceptanceRequestEnqueue, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Send acceptance request", "Engine asks the Orchestrator to decide on a document.",
            "POST /api/engine/channel/outbox/acceptance-request — ChannelEndpoints.EnqueueAcceptanceRequestFromEngine", machinery: true),
        Effect(ExternalEffect.LlmCall, ActionGroup.ModelInvocation, ActionRisk.Mutating, "LLM call", "Dispatch an LLM call (Seam A observes and never blocks — epic decision D1: 44 of 45 calling workflows have no human route).",
            "POST /api/v1/llm/call — LlmCallEndpoints.CallLlm", reversible: false, min: 20),
        Effect(ExternalEffect.GitBranchCreate, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Create branch", "Create a branch on the git platform.",
            "POST /api/v1/git/{owner}/{repo}/branches — GitEndpoints.CreateBranch", min: 35),
        Effect(ExternalEffect.GitBranchDelete, ActionGroup.SourceControlWrite, ActionRisk.Destructive, "Delete branch", "Delete a branch on the git platform.",
            "DELETE /api/v1/git/{owner}/{repo}/branches — GitEndpoints.DeleteBranch", reversible: false, min: 95),
        Effect(ExternalEffect.GitPullRequestCreate, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Create pull request", "Open a pull request on the git platform (known bypass: defeatable by git push under tool:git_operations.write).",
            "POST /api/v1/git/{owner}/{repo}/pull-requests — GitEndpoints.CreatePullRequest", min: 35),
        // Story 43-12 — the coarse effect:git.pull-request.merge is RETIRED; merge
        // splits by PR base branch into the zone-ladder trio (55/60/65). All THREE
        // bind the ONE merge route (multi-binding, Program.cs) and a per-request
        // selector picks the key from the PR base, failing closed to git.merge.main.
        // Grading is the coarse key's, carried: SourceControlWrite, Mutating,
        // reversible:false (a merge cannot be un-merged). The three SiteKeys share
        // the SAME route part (so the binding sweep's RoutePartOf == route holds for
        // all three) but differ in the handler-description suffix, so the effect
        // plane's DUPLICATE_SITE_KEY uniqueness is satisfied.
        Effect(ExternalEffect.GitMergeDev, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Merge pull request to dev", "Merge a pull request whose base branch is the dev trunk.",
            "PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/merge — GitEndpoints.MergePullRequest (PR base 'dev')", reversible: false, min: 55),
        Effect(ExternalEffect.GitMergeQa, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Merge pull request to qa", "Merge a pull request whose base branch is the qa trunk.",
            "PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/merge — GitEndpoints.MergePullRequest (PR base 'qa')", reversible: false, min: 60),
        Effect(ExternalEffect.GitMergeMain, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Merge pull request to main", "Merge a pull request whose base branch is main (and the fail-closed default for any other or unreadable base).",
            "PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/merge — GitEndpoints.MergePullRequest (PR base 'main'; fail-closed default)", reversible: false, min: 65),
        Effect(ExternalEffect.GitReleaseCreate, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Create release", "Cut a release on the git platform.",
            "POST /api/v1/git/{owner}/{repo}/releases — GitEndpoints.CreateRelease", min: 35),
        // Story 43-12 — RESERVED rows (no performer in the tree). Each carries a
        // reserved SiteKey that matches no route, so the binding sweep ignores it and
        // IActionEnforcementSites.For(key) is empty — which is exactly the
        // "not enforced anywhere yet" state AC5 requires the policy view to render.
        // git.checks.bypass → SourceControlWrite, Mutating, reversible:false (a merge
        // that rode the bypass cannot be un-ridden).
        Effect(ExternalEffect.GitChecksBypass, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Bypass required checks", "Bypass the required-status-checks gate on a merge. RESERVED (Story 43-12): zone level 50, no action in the tree performs it — the key is reserved before anything does so the first caller cannot ship ungoverned.",
            "RESERVED (Story 43-12) — no performer in the tree: nothing bypasses required checks yet", reversible: false, min: 50),
        // security.scan.override → SourceControlWrite, Destructive, reversible:false (a
        // merge that rode the override cannot be un-ridden). RESERVED: the issue cycle
        // (SingleIssueCycleWorkflow, SecurityScanRoute "Blocked") never continues past a
        // blocked scan — it posts the findings and hands the issue to a person. Level
        // 100 is the top of the dial; no code path performs the override at any dial.
        Effect(ExternalEffect.SecurityScanOverride, ActionGroup.SourceControlWrite, ActionRisk.Destructive, "Override a security scan block", "Take a pull request past a security scan that found a high or critical finding. RESERVED: zone level 100, no action in the tree performs it — a blocked scan always goes to a person, and the key is reserved so the first automated override cannot ship ungoverned.",
            "RESERVED — no performer in the tree: SingleIssueCycleWorkflow stops at a blocked security scan (needs-human)", reversible: false, min: 100),
        // git.webhook.register → SourceControlWrite, Mutating, reversible:true (a
        // webhook can be deleted). LIVE as of Epic 31 P4 M3 (2026-08-08): the first
        // production caller landed and it is PROVISIONING PLUMBING — the
        // WebhookRegistrationService invoked server-side at platform connect (SaaS)
        // and by the single-user startup validator; no LLM path performs it. Per this
        // row's own 43-12/43-13 note ("if the first caller is provisioning plumbing,
        // this row moves to the machinery inventory in the wiring PR") it is now
        // machinery: a deterministic write executing a decision gated elsewhere (the
        // human's platform-connect action / the operator's Platform: config), off the
        // dial, audited via GIT.WEBHOOK_REGISTER.* DCB events. Like every machinery
        // row it carries no level semantics (min = AutonomyDial.Min — the evaluator
        // invariants require DefaultMinAutonomy == Min for machinery); the recorded
        // create-infrastructure zone (85) lives in the 43-12 history should an LLM
        // path ever bind it — that binding would be a reclassification back onto the
        // dial, reviewed here.
        Effect(ExternalEffect.GitWebhookRegister, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Register webhook", "Register a repo webhook, minting a durable ingress path. LIVE (Epic 31 P4 M3): performed by the server-initiated WebhookRegistrationService at platform connect / single-user startup — provisioning machinery, off the dial per the Story 43-12 note; every registration (and every skip) emits a GIT.WEBHOOK_REGISTER.* audit event.",
            "Tamma.Api.Services.Webhooks.Registration.WebhookRegistrationService — server-initiated at platform connect + single-user startup validation", machinery: true),
        // Story 31-13 — PR operations (source-control-write). Enforceable-but-unbound:
        // the routes named in each SiteKey do not exist yet (no .Governs binding), the
        // same green pattern effect:secret.read used when first minted. review-comment
        // is PR review OUTPUT, so it sits in the level-40 "Approve PRs" zone; the rest
        // are level 35 (create branch / PR zone).
        Effect(ExternalEffect.GitPullRequestClose, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Close pull request", "Close a pull request on the git platform.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/close — GitEndpoints.ClosePullRequest", min: 35),
        Effect(ExternalEffect.GitPullRequestReopen, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Reopen pull request", "Reopen a closed pull request on the git platform.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/reopen — GitEndpoints.ReopenPullRequest", min: 35),
        Effect(ExternalEffect.GitPullRequestComment, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Comment on pull request", "Post a comment on a pull request.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/comments — GitEndpoints.PostPullRequestComment", min: 35),
        Effect(ExternalEffect.GitPullRequestReviewComment, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Post PR review comment", "Post a review comment on a pull request (review output — the 'Approve PRs' zone).",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/review-comments — GitEndpoints.PostPullRequestReviewComment", min: 40),
        Effect(ExternalEffect.GitPullRequestRequestReviewers, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Request PR reviewers", "Request reviewers on a pull request.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/reviewers — GitEndpoints.RequestReviewers", min: 35),
        Effect(ExternalEffect.GitPullRequestLabel, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Set pull request labels", "Set the labels on a pull request.",
            "PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/labels — GitEndpoints.SetPullRequestLabels", min: 35),
        Effect(ExternalEffect.GitPullRequestSetDraft, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Set pull request draft state", "Toggle a pull request between draft and ready-for-review.",
            "PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/draft — GitEndpoints.SetPullRequestDraft", min: 35),
        // branch-sync — writes a merge commit to the PR branch, never to the base. Level 35
        // (the create branch / PR zone): reversible by reverting the merge commit.
        Effect(ExternalEffect.GitPullRequestSyncBranch, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Sync pull request branch", "Merge (or rebase) the base branch into a Tamma pull request branch.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/sync — GitEndpoints.SyncPullRequestBranch", min: 35),
        Effect(ExternalEffect.GitPullRequestReviewReply, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Reply in PR review thread", "Reply inside a pull request review thread, and resolve it when asked.",
            "POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/review-threads/reply — GitEndpoints.ReplyToReviewThread", min: 35),
        // Story 40-1 AC7 — runner scaffold. Level 35 (create branch / PR zone): the
        // install creates a branch + commit and OPENS A PR; nothing lands on the
        // default branch until a person merges it. Reversible (close the PR /
        // delete the branch).
        Effect(ExternalEffect.GitRunnerInstall, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Install agent runner", "Commit the canonical Tamma agent runner set (workflow + scripts) to a branch of the repo and open a pull request for it.",
            "POST /api/v1/repos/{owner}/{repo}/runner/install — RunnerScaffoldEndpoints.Install", min: 35),
        // project-setup flow — the bootstrap pull request (config + runner set) at the runner
        // install's level: a reviewable PR a person merges, never the default branch.
        Effect(ExternalEffect.GitProjectSetupBootstrap, ActionGroup.SourceControlWrite, ActionRisk.Mutating, "Open the project setup pull request", "Commit .tamma/config.json and the Tamma agent runner set to tamma/project-setup and open a pull request for it.",
            "POST /api/v1/git/{owner}/{repo}/project-setup/bootstrap — ProjectSetupEndpoints.Bootstrap", min: 35),
        // SiteKey carries `{n:int}` (corrected 2026-07-30, 43-8 AC1 step 3) — the
        // live pattern is MapPatch("/api/v1/git/{owner}/{repo}/issues/{n:int}").
        Effect(ExternalEffect.GitIssuePatch, ActionGroup.IssueTracking, ActionRisk.Mutating, "Update issue", "Update an issue on the git platform.",
            "PATCH /api/v1/git/{owner}/{repo}/issues/{n:int} — GitEndpoints.UpdateIssue", min: 35),
        Effect(ExternalEffect.JiraTicketPatch, ActionGroup.IssueTracking, ActionRisk.Mutating, "Update Jira ticket", "Update a Jira ticket.",
            "PATCH /api/v1/jira/tickets/{ticketId} — JiraEndpoints.UpdateTicket", min: 35),
        // Story 31-13 — the formerly-ungoverned issue callbacks (issue-tracking).
        // Enforceable-but-unbound: the /api/engine/* routes named here do not exist
        // yet (no .Governs binding) — the same green pattern effect:secret.read used
        // when first minted. All level 35.
        Effect(ExternalEffect.GitIssueCreate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Create issue", "Create an issue on the git platform.",
            "POST /api/engine/create-issue — EngineEndpoints.CreateIssue", min: 35),
        Effect(ExternalEffect.GitIssueComment, ActionGroup.IssueTracking, ActionRisk.Mutating, "Comment on issue", "Post a comment on an issue.",
            "POST /api/engine/issue-comment — EngineEndpoints.PostIssueComment", min: 35),
        Effect(ExternalEffect.GitIssueLabelsSet, ActionGroup.IssueTracking, ActionRisk.Mutating, "Set issue labels", "Add labels to an issue.",
            "POST /api/engine/issue-labels — EngineEndpoints.PostIssueLabels", min: 35),
        Effect(ExternalEffect.GitIssueLabelsRemove, ActionGroup.IssueTracking, ActionRisk.Mutating, "Remove issue label", "Remove a label from an issue.",
            "DELETE /api/engine/issue-labels/{repo}/{issueNumber}/{label} — EngineEndpoints.DeleteIssueLabel", min: 35),
        Effect(ExternalEffect.CiTestsTrigger, ActionGroup.CiAndTest, ActionRisk.Command, "Trigger CI tests", "Trigger a CI test run.",
            "POST /api/v1/ci/{owner}/{repo}/test-runs — CiEndpoints.TriggerTests", min: 30),
        Effect(ExternalEffect.AgentDispatchRun, ActionGroup.ModelInvocation, ActionRisk.Command, "Dispatch agent run", "Trigger an external agent run.",
            "POST /api/v1/agent-dispatch/{owner}/{repo}/runs — AgentDispatchEndpoints.TriggerRun",
            sensitive: SensitiveActionCatalog.AgentDispatchSucceeded, min: 80),
        Effect(ExternalEffect.NotifySlackQueue, ActionGroup.ExternalComms, ActionRisk.Mutating, "Queue Slack message", "Queue an outbound Slack message.",
            "POST /api/v1/notifications/slack — NotificationEndpoints.QueueSlack", reversible: false, min: 75),
        Effect(ExternalEffect.NotifyEmailSend, ActionGroup.ExternalComms, ActionRisk.Mutating, "Send email", "Send an outbound email (a sent message cannot be unsent).",
            "POST /api/v1/notifications/email — EmailEndpoints.SendEmail", reversible: false, min: 75),
        // SHIPS AT LEVEL 80 (the unbounded-execution zone) — the earlier
        // AlwaysHuman treatment (reversed 2026-07-30) was itself superseded by the
        // zone model (Story 43-11, 2026-08-03). MCP is no longer human-at-every-dial;
        // it is human at the SHIPPED default dial of 70 (80 > 70 → below-min-autonomy)
        // and automates once a deployment dials to ≥ 80, alongside shell_execute and
        // agent-dispatch, which is the honest cost of not having a per-server/per-tool
        // gate. The MCP-needs-a-person default therefore holds only until an operator
        // raises the dial, not unconditionally. See docs/stories/epic-43/story-43-11
        // (Amendment 4 / re-audit) for why 80 rather than AlwaysHuman.
        //
        // The reasoning that put MCP above the ordinary tolerance still stands and
        // is why 80 (not 25/35 like the other tool effects):
        //
        //  1. THE SAFETY ARGUMENT DOES NOT HOLD FOR MCP. Epic D2 tolerates an
        //     unclassified action at RUNTIME because the drift harnesses make it
        //     UNMERGEABLE in CI. No harness can enumerate an MCP server's tools —
        //     the tool list lives in a separate process behind
        //     POST /api/kb/mcp/tools/invoke and is not derivable from this tree —
        //     so for MCP the CI half of that bargain does not exist and never
        //     becomes unmergeable. An open capability class that is both
        //     unenforceable and drift-invisible is not a tolerated gap; it is the
        //     hole the epic exists to close.
        //  2. THE BLAST RADIUS IS EMPTY TODAY. No MCP tool executor is registered
        //     (ToolExecutorRegistry holds file_read/file_write/search_code/
        //     shell_execute/git_operations/run_tests), so an `mcp__*` name emitted
        //     into the tool loop already terminates as "Unknown tool"; and the one
        //     route that does invoke MCP is a human-authenticated
        //     SettingsManage endpoint, not an agent path. Nothing that works today
        //     stops working.
        //
        // Reversible by an admin lowering the dial or, once MCP can be catalogued
        // per server/tool and swept, a per-action policy row.
        // Pinned by McpToolInvoke_ShipsAtTheUnboundedExecutionZone.
        //
        // SiteKey corrected 2026-07-29 (adversarial review F16). It previously read
        // "POST /api/kb/mcp/servers/{id}/start|stop", which is not a route pattern:
        // the alternation matches no registered route, so 43-8's binding sweep
        // (RoutePartOf(SiteKey) == $"{method} {RawText}", ordinal) could NEVER bind
        // this member to anything — not the start route, not the stop route, and not
        // the invocation route, which the SiteKey did not name at all. It now names
        // the ONE registered route that actually invokes a tool
        // (Program.cs `kb.MapPost("/mcp/tools/invoke", KbEndpoints.InvokeMcpTool)`),
        // verbatim. The server start/stop pair is MCP-server LIFECYCLE, not tool
        // invocation; it has no catalog member of its own and gaining one is a
        // vocabulary decision, not a SiteKey repair. Risk grade deliberately
        // UNCHANGED (the DefaultMinAutonomy is not — see the block above).
        Effect(ExternalEffect.McpToolInvoke, ActionGroup.ModelInvocation, ActionRisk.Command, "Invoke MCP tool", "Invoke an MCP tool. ONE COARSE MEMBER — no per-server/per-tool granularity, and NO drift signal: adding a server, or a tool on an existing server, changes nothing in this catalog and nothing in CI. Because the 'unclassified is unmergeable in CI' half of epic D2 cannot exist here, it sits in the unbounded-execution zone (level 80): a person decides at the shipped default dial, and it automates only once an operator raises the dial to 80 or higher.",
            "POST /api/kb/mcp/tools/invoke — KbEndpoints.InvokeMcpTool", reversible: false,
            min: 80),
        // MACHINERY (43-11 Amendment 4): the reveal is the plumbing credential
        // fetch — how an authorized action gets its credential; gating it would
        // demand a human per fetch. Enforceable=false, machinery=true, off the
        // dial. What the dial governs is effect:secret.read below.
        Effect(ExternalEffect.SecretReveal, ActionGroup.Secrets, ActionRisk.ReadOnly, "Reveal secret", "Plumbing credential fetch for an already-authorized use (machinery — off the dial; what governs an LLM seeing a secret value is effect:secret.read).",
            "GET /api/v1/secrets/reveal/{token} — SecretEndpoints.RevealSecret",
            sensitive: SensitiveActionCatalog.SecretReveal, enforceable: false, machinery: true),
        // 43-11 Amendment 4 / Story 42-10: an LLM reading a secret VALUE into model
        // context is ONE action at 90 (manage-secrets zone). A value in a transcript
        // can leak, so it is always a gated, audited decision. Distinct SiteKey from
        // secret.reveal or DUPLICATE_SITE_KEY boots the app. Caller-kind LLM (43-13).
        Effect(ExternalEffect.SecretRead, ActionGroup.Secrets, ActionRisk.ReadOnly, "Read secret value", "An LLM reads a secret value into model context (top-zone, level 90). Enforced at the reveal route for LLM callers; best-effort graded for shell reads in the tool loop.",
            "GET /api/v1/secrets/reveal/{token} — LLM-caller value read into model context (42-10)",
            reversible: false, sensitive: SensitiveActionCatalog.SecretRead, enforceable: true, min: 90),
        // Story 42-10 (AC3, D4) — same executor as tool:shell_execute, same
        // profile-dependent shipped level (80 unsandboxed / 40 sandboxed).
        Effect(ExternalEffect.ProcessSpawn, ActionGroup.CommandExecution, ActionRisk.Command, "Spawn process", "Spawn an OS process inside the tool loop.",
            "Tamma.Activities.LlmCall.Tools.ShellExecuteTool → ProcessStartInfo", reversible: false, min: shellShippedLevel),
        // server-access — opening a shell session on a server. The environment access table
        // decides first (local/dev auto, qa ask, staging/prod human); this key automates only
        // where the table says auto. Level 80: unbounded execution zone.
        Effect(ExternalEffect.ShellOpen, ActionGroup.CommandExecution, ActionRisk.Command, "Open a server shell", "Open a shell session on a server through the project's own access path (local/dev may run alone; qa, staging and prod wait for a person).",
            "Tamma.ElsaServer.Workflows.ServerAccessWorkflow — session gate", reversible: false, min: 80),
        // user-data-access — real user data (staging/prod only). Always a person: the flow
        // waits for an approval whatever this key resolves to; the key can only refuse.
        // Level 100: the top of the dial.
        Effect(ExternalEffect.UserDataAccess, ActionGroup.CommandExecution, ActionRisk.Destructive, "Access real user data", "Use real user data in staging or prod. A person always approves; prod needs someone other than the requester when the org has more than one person.",
            "Tamma.ElsaServer.Workflows.UserDataAccessWorkflow — access gate", reversible: false, min: 100),
        // Story 43-12 — the coarse effect:deploy.promote-prod is RETIRED; deploy
        // splits by target environment (dev 70 / qa 75 / staging 85 / prod 90; the
        // environments are local / dev / qa / staging / prod and local never
        // deploys). The shipped pipeline is dev -> staging -> prod, so
        // effect:deploy.qa is a RESERVED row (real catalog row at its zone level,
        // no performer) until a project adds a qa stage. deploy.prod is gated at the
        // prod-approval decision, where — since the 2026-08-18 owner directive — the
        // autonomy gate's answer for this key DECIDES the routing (automated →
        // orchestrator deploys; below the dial → human wait; denied → refusal).
        // Grading: deploy.prod → Destructive/irreversible (promote-prod's grading,
        // carried); the non-prod environments → Command/reversible:true (a non-prod
        // environment is redeployable — a judgement call).
        Effect(ExternalEffect.DeployDev, ActionGroup.DeployControl, ActionRisk.Command, "Deploy to dev", "Dev stage transition (the deploy itself runs inside the LLM tool loop — see the deploy-control group description). A non-prod environment is redeployable, so reversible.",
            "Tamma.ElsaServer.Workflows.DeploymentPipelineWorkflow — dev stage transition", min: 70),
        Effect(ExternalEffect.DeployQa, ActionGroup.DeployControl, ActionRisk.Command, "Deploy to qa", "Deploy to the qa environment. RESERVED: zone level 75, no qa stage exists in DeploymentPipelineWorkflow (dev -> staging -> prod) — nothing performs it.",
            "RESERVED — no performer in the tree: the qa stage does not exist in DeploymentPipelineWorkflow", min: 75),
        Effect(ExternalEffect.DeployStaging, ActionGroup.DeployControl, ActionRisk.Command, "Deploy to staging", "Staging stage transition (the deploy itself runs inside the LLM tool loop — see the deploy-control group description). A non-prod environment is redeployable, so reversible.",
            "Tamma.ElsaServer.Workflows.DeploymentPipelineWorkflow — staging stage transition", min: 85),
        // deploy.prod carries promote-prod's grading verbatim. Its level IS the
        // production gate since 2026-08-18: dial >= 90 deploys under the
        // orchestrator, below waits for a human (mode no longer forces the wait).
        Effect(ExternalEffect.DeployProd, ActionGroup.DeployControl, ActionRisk.Destructive, "Promote to production", "Production promotion stage transition (the deploy itself runs inside the LLM tool loop — see the deploy-control group description).",
            "Tamma.ElsaServer.Workflows.DeploymentPipelineWorkflow — production stage transition", reversible: false, min: 90),
        // prod-logging-setup — deploying a new production logging setup changes production
        // hosting and cost, so it sits at the production zone level (90). Seam E gates it
        // after a person has merged the setup pull request.
        Effect(ExternalEffect.ObservabilitySetup, ActionGroup.DeployControl, ActionRisk.Destructive, "Set up production logging", "Deploy a new production logging setup (backend, retention, alerts, dashboards); it changes production hosting and cost.",
            "Tamma.ElsaServer.Workflows.ProdLoggingSetupWorkflow — setup deploy gate", reversible: false, min: 90),
        Effect(ExternalEffect.DeployRollback, ActionGroup.DeployControl, ActionRisk.Destructive, "Roll back production", "Production rollback branch (same LLM-tool-loop limitation as promote).",
            "Tamma.ElsaServer.Workflows.DeploymentPipelineWorkflow — RollbackProduction branch", reversible: false, min: 95),
        // db flow — per-environment database keys, the db twins of deploy.*. Access table:
        // read is automatic everywhere (prod reads use a read-only role and no user-data
        // columns); writes and migrations are automatic in dev / qa, "ask" in staging (85, the
        // dial decides), and a person in prod (95). local is never gated; an unlabelled
        // environment counts as prod. A missing recent backup stops staging / prod work.
        Effect(ExternalEffect.DbRead, ActionGroup.DeployControl, ActionRisk.ReadOnly, "Read a database", "Read a project's database from its runner (prod: read-only role, no user-data columns).",
            "Tamma.ElsaServer.Workflows.DbWorkflow — read", min: 10),
        Effect(ExternalEffect.DbWriteDev, ActionGroup.DeployControl, ActionRisk.Command, "Change rows in dev", "Checked update / delete in the dev database (dry run, then a count-checked write).",
            "Tamma.ElsaServer.Workflows.DbWorkflow — write, dev", min: 60),
        Effect(ExternalEffect.DbWriteQa, ActionGroup.DeployControl, ActionRisk.Command, "Change rows in qa", "Checked update / delete in the qa database.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — write, qa", min: 65),
        Effect(ExternalEffect.DbWriteStaging, ActionGroup.DeployControl, ActionRisk.Destructive, "Change rows in staging", "Checked update / delete in the staging database; needs a recent backup.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — write, staging", reversible: false, min: 85),
        Effect(ExternalEffect.DbWriteProd, ActionGroup.DeployControl, ActionRisk.Destructive, "Change rows in prod", "Checked update / delete in the prod database; needs a recent backup and normally a person.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — write, prod", reversible: false, min: 95),
        Effect(ExternalEffect.DbMigrateDev, ActionGroup.DeployControl, ActionRisk.Command, "Migrate dev", "Apply merged migrations to the dev database and check the schema.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — migrate, dev", min: 60),
        Effect(ExternalEffect.DbMigrateQa, ActionGroup.DeployControl, ActionRisk.Command, "Migrate qa", "Apply merged migrations to the qa database and check the schema.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — migrate, qa", min: 65),
        Effect(ExternalEffect.DbMigrateStaging, ActionGroup.DeployControl, ActionRisk.Destructive, "Migrate staging", "Apply merged migrations to the staging database; needs a recent backup.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — migrate, staging", reversible: false, min: 85),
        Effect(ExternalEffect.DbMigrateProd, ActionGroup.DeployControl, ActionRisk.Destructive, "Migrate prod", "Apply merged migrations to the prod database; needs a recent backup and normally a person.",
            "Tamma.ElsaServer.Workflows.DbWorkflow — migrate, prod", reversible: false, min: 95),
        // hosting — plan, write and apply a project's hosting and config. A person always
        // approves (the hosting PR merge, then the pipeline's stage waits from the access
        // table), so this key can only refuse. Level 90, like deploy.prod.
        Effect(ExternalEffect.HostingChange, ActionGroup.DeployControl, ActionRisk.Command, "Change hosting", "Plan and apply a project's hosting or config change. A person always approves; this key can only turn the flow off.",
            "Tamma.ElsaServer.Workflows.HostingWorkflow — start gate", reversible: false, min: 90),
        // Story 41-30 (D8) — the scheduled-trigger admin mutations. Grouped
        // platform-automation (43-3's grouping for the seam): the consequence
        // at completion is arming/changing/stopping platform automation, not a
        // source-control or deploy effect. All Mutating + reversible (a
        // schedule row can be re-created; the workflows a schedule DISPATCHES
        // are separately gated by their own catalog members).
        Effect(ExternalEffect.ScheduleCreate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Create schedule", "Create a scheduled trigger (arms a recurring per-tenant workflow dispatch; run-now claims a manual window on an existing schedule).",
            "POST /api/admin/scheduled-triggers — ScheduledTriggerEndpoints.Create", min: 20),
        Effect(ExternalEffect.ScheduleUpdate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update schedule", "Update a scheduled trigger's cron / target / enabled flag / input.",
            "PUT /api/admin/scheduled-triggers/{id} — ScheduledTriggerEndpoints.Update", min: 20),
        Effect(ExternalEffect.ScheduleDelete, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Delete schedule", "Delete a scheduled trigger (stops a tenant's recurring audit; audited via SCHEDULE.TRIGGER.CHANGED).",
            "DELETE /api/admin/scheduled-triggers/{id} — ScheduledTriggerEndpoints.Delete", min: 20),
        // Story 44-2 (AC10) — the native tracker's ten mutating routes. ALL ten
        // land in issue-tracking: the group's partition rule is KIND OF
        // CONSEQUENCE AT COMPLETION, and every one of these completes by
        // changing what the tracker says the work is. That includes the
        // preferences pair — rejected alternative: platform-automation "because
        // it is configuration", which would put a tenant's default project in
        // the same admin lever as the outbox sweeper and hide it from anyone
        // gating the tracker. The group description already reads "issues and
        // tickets on the configured tracker platforms"; the native tracker IS
        // one of those, and 44-2 is the story that makes it the default one.
        // MinAutonomy = AutonomyDial.Min throughout (behaviour-preserving, epic
        // decision D1: nothing gates these today). Risk grades the CONSEQUENCE,
        // not the caller: the two deletes that can destroy user work are
        // Destructive + irreversible; the preferences delete is Mutating
        // because re-setting it restores the state exactly.
        //
        // SiteKeys carry the ROUTE CONSTRAINTS (`{projectId:guid}`, `{id:guid}`),
        // corrected 2026-07-29 (adversarial review MODERATE-5). 43-8's binding sweep
        // compares RoutePartOf(SiteKey) against the endpoint's RawText ORDINALLY and
        // does not strip constraints, so the six constraint-bearing SiteKeys as first
        // written ("{projectId}", "{id}") would have been rejected the moment 43-9
        // bound them. The SiteKey must be the live pattern verbatim, not a prettified
        // rendering of it.
        Effect(ExternalEffect.TrackerProjectCreate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Create project", "Create a native tracker project, minting the frozen key prefix every work item in it inherits.",
            "POST /api/projects — TrackerEndpoints.CreateProject", min: 20),
        Effect(ExternalEffect.TrackerProjectUpdate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Update project", "Update a native tracker project's name, description, repository binding, estimate scale or archive state.",
            "PATCH /api/projects/{projectId:guid} — TrackerEndpoints.PatchProject", min: 20),
        Effect(ExternalEffect.TrackerProjectDelete, ActionGroup.IssueTracking, ActionRisk.Destructive, "Delete project", "Delete a native tracker project (refused while it holds work items — FK RESTRICT → 409 — but an empty project's removal is not undoable).",
            "DELETE /api/projects/{projectId:guid} — TrackerEndpoints.DeleteProject", reversible: false, min: 95),
        Effect(ExternalEffect.TrackerWorkItemCreate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Create work item", "File a native work item, consuming the project's number sequence (the minted key is frozen from that moment).",
            "POST /api/work-items — TrackerEndpoints.CreateWorkItem", min: 20),
        Effect(ExternalEffect.TrackerWorkItemUpdate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Update work item", "Patch a native work item's title, description, kind, priority, type, iteration, estimate or external ref (single-field tri-state patch).",
            "PATCH /api/work-items/{id:guid} — TrackerEndpoints.PatchWorkItem", min: 20),
        Effect(ExternalEffect.TrackerWorkItemDelete, ActionGroup.IssueTracking, ActionRisk.Destructive, "Delete work item", "Delete a native work item (refused while children exist — 409 naming them; otherwise the row and its relation edges are gone).",
            "DELETE /api/work-items/{id:guid} — TrackerEndpoints.DeleteWorkItem", reversible: false, min: 95),
        Effect(ExternalEffect.TrackerWorkItemAssign, ActionGroup.IssueTracking, ActionRisk.Mutating, "Assign work item", "Set or clear a native work item's assignee (its own member, because assignment is the axis Story 39-20's access model will govern).",
            "POST /api/work-items/{id:guid}/assign — TrackerEndpoints.AssignWorkItem", min: 20),
        Effect(ExternalEffect.TrackerWorkItemSetStatus, ActionGroup.IssueTracking, ActionRisk.Mutating, "Move work item status", "Transition a native work item's status (its own member: an admin may plausibly gate a status move without gating a title edit).",
            "POST /api/work-items/{id:guid}/status — TrackerEndpoints.SetWorkItemStatus", min: 20),
        Effect(ExternalEffect.TrackerPreferencesSet, ActionGroup.IssueTracking, ActionRisk.Mutating, "Set tracker preferences", "Write the tracker preference row (default project / default kind / board grouping) — TENANT-wide configuration in SaaS, not a personal setting.",
            "PUT /api/tracker/preferences — TrackerEndpoints.PutPreferences", min: 20),
        Effect(ExternalEffect.TrackerPreferencesDelete, ActionGroup.IssueTracking, ActionRisk.Mutating, "Reset tracker preferences", "Delete the tracker preference row so the shipped defaults apply again.",
            "DELETE /api/tracker/preferences — TrackerEndpoints.DeletePreferences", min: 20),
        // Story 44-3 (AC10/AC11) — hierarchy, ranking, and the BacklogOrdering apply seam.
        // All three sit in issue-tracking at level 20 (write-own-records zone, matching
        // every other non-delete native tracker mutation) and are born `.Governs`-bound
        // in Program.cs so 43-8's shrink-only ungoverned-route ratchet stays intact.
        // SiteKeys carry `:guid` verbatim for ordinal parity with RoutePattern.RawText.
        Effect(ExternalEffect.TrackerWorkItemReparent, ActionGroup.IssueTracking, ActionRisk.Mutating, "Reparent work item", "Set or clear a native work item's parent inside its project (validated for cycles, max depth, and the Epic kind rule).",
            "POST /api/work-items/{id:guid}/parent — TrackerEndpoints.SetParent", min: 20),
        Effect(ExternalEffect.TrackerWorkItemMove, ActionGroup.IssueTracking, ActionRisk.Mutating, "Move work item rank", "Reorder a native work item between two neighbours in the project backlog (single-row fractional-index rank update).",
            "POST /api/work-items/{id:guid}/move — TrackerEndpoints.MoveWorkItem", min: 20),
        Effect(ExternalEffect.TrackerBacklogApplyOrdering, ActionGroup.IssueTracking, ActionRisk.Mutating, "Apply backlog ordering", "Apply an accepted backlog-ordering document to a project's work-item ranks in one idempotent transaction.",
            "POST /api/projects/{projectId:guid}/apply-ordering — TrackerEndpoints.ApplyOrdering", min: 20),
        // Story 44-4 (AC11/AC12) — iterations, commitment, and the SprintPlan apply seam.
        // Non-delete mutations sit at level 20 (write-own-records zone, matching every
        // other non-delete native tracker write); iteration delete is Destructive and
        // irreversible at level 95 (matching project/work-item delete under Story 43-11).
        // All six are born `.Governs`-bound in Program.cs with verbatim `:guid` SiteKeys.
        Effect(ExternalEffect.TrackerIterationCreate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Create iteration", "Create a time-boxed iteration inside a native tracker project.",
            "POST /api/projects/{projectId:guid}/iterations — TrackerEndpoints.CreateIteration", min: 20),
        Effect(ExternalEffect.TrackerIterationUpdate, ActionGroup.IssueTracking, ActionRisk.Mutating, "Update iteration", "Patch a native tracker iteration's metadata or transition its lifecycle (planned → active → closed with carry-over).",
            "PATCH /api/iterations/{id:guid} — TrackerEndpoints.PatchIteration", min: 20),
        Effect(ExternalEffect.TrackerIterationDelete, ActionGroup.IssueTracking, ActionRisk.Destructive, "Delete iteration", "Delete a native tracker iteration permanently (committed work items survive with IterationId set to null, but the sprint record cannot be restored).",
            "DELETE /api/iterations/{id:guid} — TrackerEndpoints.DeleteIteration", reversible: false, min: 95),
        Effect(ExternalEffect.TrackerIterationCommit, ActionGroup.IssueTracking, ActionRisk.Mutating, "Commit items to iteration", "Bulk-commit work items from the same project into an iteration.",
            "POST /api/iterations/{id:guid}/items — TrackerEndpoints.CommitIterationItems", min: 20),
        Effect(ExternalEffect.TrackerIterationUncommit, ActionGroup.IssueTracking, ActionRisk.Mutating, "Uncommit item from iteration", "Remove a work item from an iteration, returning it to the project backlog.",
            "DELETE /api/iterations/{id:guid}/items/{workItemId:guid} — TrackerEndpoints.UncommitIterationItem", min: 20),
        Effect(ExternalEffect.TrackerIterationApplyPlan, ActionGroup.IssueTracking, ActionRisk.Mutating, "Apply sprint plan", "Apply an accepted sprint-plan document's committed items to a native tracker iteration in one idempotent transaction.",
            "POST /api/iterations/{id:guid}/apply-plan — TrackerEndpoints.ApplySprintPlan", min: 20),

        // Story 43-8 (AC1 step 2, carve-out §A1 #1 closed 2026-07-30) — the four
        // MentorshipController [HttpPost] actions, the repo's only attribute-routed
        // controller and the only day-one users of the [Governs] attribute shape.
        //
        // GROUP — model-invocation, by the 43-3 D1 partition rule (kind of
        // consequence AT COMPLETION): completing any of these leaves an autonomous,
        // LLM-driven agent run started / suspended / resumed / terminated. That is
        // the same consequence as effect:agent-dispatch.run, which already sits
        // here. REJECTED alternative: platform-automation "because it starts a
        // workflow" — that group is platform HOUSEKEEPING (engine mediation writes,
        // sweepers, platform tasks), and filing an agent-run control there would
        // bury it in the same admin lever as the outbox sweeper, invisible to
        // anyone gating model invocation.
        //
        // RISK — graded on the CONSEQUENCE, not the caller (the 44-2 rule):
        // start is Command (it causes agent execution) and irreversible (the
        // guidance, reviews and commits the run performs while it lives cannot be
        // undone by cancelling the session afterwards); pause/resume are Mutating
        // and exactly reversible by each other; cancel is Destructive and
        // irreversible (the workflow instance is terminated and the in-flight run
        // abandoned — a new session is a new run, not a restoration).
        //
        // MinAutonomy — AutonomyDial.Min for all four (the Effect() helper's only
        // value): behaviour-preserving per epic decision D1. Nothing gates these
        // today and cataloguing them changes nothing at runtime.
        //
        // SiteKeys are the LIVE attribute-routed patterns verbatim, constraints
        // included ({sessionId:guid}), normalised with a leading slash the way
        // GovernanceHostFixture normalises controller RawText.
        Effect(ExternalEffect.MentorshipSessionStart, ActionGroup.ModelInvocation, ActionRisk.Command, "Start mentorship session", "Open a mentorship session and dispatch the mentorship workflow — after this completes an autonomous agent run is under way.",
            "POST /api/Mentorship/start — MentorshipController.StartMentorship", reversible: false, min: 20),
        Effect(ExternalEffect.MentorshipSessionPause, ActionGroup.ModelInvocation, ActionRisk.Mutating, "Pause mentorship session", "Suspend a running mentorship workflow (resume restores it exactly).",
            "POST /api/Mentorship/sessions/{sessionId:guid}/pause — MentorshipController.PauseSession", min: 20),
        Effect(ExternalEffect.MentorshipSessionResume, ActionGroup.ModelInvocation, ActionRisk.Mutating, "Resume mentorship session", "Put a paused mentorship workflow back into execution.",
            "POST /api/Mentorship/sessions/{sessionId:guid}/resume — MentorshipController.ResumeSession", min: 20),
        Effect(ExternalEffect.MentorshipSessionCancel, ActionGroup.ModelInvocation, ActionRisk.Destructive, "Cancel mentorship session", "Terminate a mentorship workflow instance — the in-flight agent run is abandoned and cannot be resumed.",
            "POST /api/Mentorship/sessions/{sessionId:guid}/cancel — MentorshipController.CancelSession", reversible: false, min: 20),

        // Story 43-17 follow-up — the two /api/engine callbacks that 43-17 flagged as
        // having NO OWNER: live, LLM-reachable, sitting directly beside four siblings
        // 31-13 governed, with no catalog member and no enforcement. Each takes the
        // level of the effect CLASS it belongs to (not a new judgement), so both stay
        // below the shipped dial of 70 and this is behaviour-preserving.
        Effect(ExternalEffect.CiWorkflowDispatch, ActionGroup.CiAndTest, ActionRisk.Command, "Dispatch CI workflow", "Dispatch a CI workflow run (GitHub Actions workflow_dispatch) via the engine callback.",
            "POST /api/engine/trigger-ci — EngineEndpoints.TriggerCi", min: 30),
        // TOOLS: ExecuteTaskRequest carries EnableTools, so this route can run the
        // tool loop — it belongs on the model-invocation plane at llm.call's level,
        // not treated as a bookkeeping callback.
        Effect(ExternalEffect.LlmTaskExecute, ActionGroup.ModelInvocation, ActionRisk.Mutating, "Execute LLM task", "Run an LLM-driven task (optionally with tools) via the engine callback.",
            "POST /api/engine/execute-task — EngineEndpoints.ExecuteTask", reversible: false, min: 20),
        // Story 43-6 (2026-11-07) — the group-enforce policy write. Machinery
        // (43-13): a person configuring the gate is never gated by it (43-9 D17's
        // /decide circularity), and the only reason this member exists is that
        // 43-9's shrink-only ratchets forbid a new ungoverned mutating route —
        // binding it to a machinery member keeps both ratchets unchanged.
        // enabled=false on this row still denies a NON-human caller; a person
        // short-circuits to Automated before any row is read (CallerKind.Human).
        // Reversible: writing the opposite value (or DELETE /policy/groups/{group})
        // restores the previous state.
        Effect(ExternalEffect.GovernancePolicyGroupEnforceSet, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set group enforcement", "Write the enforce flag on the caller's group-scope autonomy policy row (policy administration — machinery, never dial-governed).",
            "PUT /api/actions/policy/groups/{group}/enforce — ActionPolicyEndpoints.PutGroupEnforce", machinery: true),
        // Story 43-18 (2026-11-26) — platform-scope action level override writes.
        // Machinery (43-13): platform-owner policy administration is never dial-governed;
        // bound so 43-9's shrink-only ratchets stay unchanged.
        Effect(ExternalEffect.GovernanceActionLevelSet, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set action level override", "Set a platform-scope override for an action's shipped automation level (policy administration — machinery, never dial-governed).",
            "PUT /api/admin/actions/levels/{ns}/{key} — ActionPolicyEndpoints.PutActionLevelOverride", machinery: true),
        Effect(ExternalEffect.GovernanceActionLevelDelete, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Delete action level override", "Remove a platform-scope action level override so the shipped default applies again (policy administration — machinery, never dial-governed).",
            "DELETE /api/admin/actions/levels/{ns}/{key} — ActionPolicyEndpoints.DeleteActionLevelOverride", machinery: true),

        // Story 39-20 (2026-11-26) — tenant-admin team & repo-access management writes.
        // Machinery (43-13): human-operated access-control administration is never
        // dial-governed; bound so 43-9's shrink-only ungoverned-route ratchet stays intact.
        Effect(ExternalEffect.AccessTeamCreate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Create team", "Create a tenant-scoped team (access-control administration — machinery, never dial-governed).",
            "POST /api/v1/orgs/{tenantId:guid}/teams — TeamEndpoints.CreateTeam", machinery: true),
        Effect(ExternalEffect.AccessTeamUpdate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update team", "Update a tenant-scoped team's metadata or default member role (access-control administration — machinery, never dial-governed).",
            "PUT /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid} — TeamEndpoints.UpdateTeam", machinery: true),
        Effect(ExternalEffect.AccessTeamDelete, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Delete team", "Delete a tenant-scoped team and its memberships/grants (access-control administration — machinery, never dial-governed).",
            "DELETE /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid} — TeamEndpoints.DeleteTeam", reversible: false, machinery: true),
        Effect(ExternalEffect.AccessTeamMemberAdd, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Add team member", "Add a member to a tenant-scoped team (access-control administration — machinery, never dial-governed).",
            "POST /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members — TeamEndpoints.AddMember", machinery: true),
        Effect(ExternalEffect.AccessTeamMemberRoleUpdate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update team member role", "Change a member's role within a tenant-scoped team (access-control administration — machinery, never dial-governed).",
            "PUT /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members/{userId:guid} — TeamEndpoints.UpdateMemberRole", machinery: true),
        Effect(ExternalEffect.AccessTeamMemberRemove, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Remove team member", "Remove a member from a tenant-scoped team (access-control administration — machinery, never dial-governed).",
            "DELETE /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members/{userId:guid} — TeamEndpoints.RemoveMember", machinery: true),
        Effect(ExternalEffect.AccessRepoRegister, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Register repository", "Register a repository in the tenant's access-control catalogue (access-control administration — machinery, never dial-governed).",
            "POST /api/v1/orgs/{tenantId:guid}/repos — RepoAccessEndpoints.RegisterRepo", machinery: true),
        Effect(ExternalEffect.AccessRepoVisibilityUpdate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update repository visibility", "Toggle a repository's visibility between tenant-wide and restricted (access-control administration — machinery, never dial-governed).",
            "PUT /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/visibility — RepoAccessEndpoints.UpdateVisibility", machinery: true),
        Effect(ExternalEffect.AccessRepoGrantUpsert, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Upsert repository access grant", "Create or update a direct user or team access grant on a repository (access-control administration — machinery, never dial-governed).",
            "PUT /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants — RepoAccessEndpoints.UpsertGrant", machinery: true),
        Effect(ExternalEffect.AccessRepoGrantRevokeById, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Revoke repository access grant by id", "Revoke a repository access grant by its identifier (access-control administration — machinery, never dial-governed).",
            "DELETE /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants/{grantId:guid} — RepoAccessEndpoints.RevokeGrantById", machinery: true),
        Effect(ExternalEffect.AccessRepoGrantRevokeByGrantee, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Revoke repository access grant by grantee", "Revoke a repository access grant by userId or teamId (access-control administration — machinery, never dial-governed).",
            "DELETE /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants — RepoAccessEndpoints.RevokeGrantByGrantee", machinery: true),

        // Story 39-17 (2026-11-26) — orchestrator agent configuration writes.
        // Machinery (43-13): human-operated principal configuration is never dial-governed;
        // bound so 43-9's shrink-only ungoverned-route ratchet stays intact.
        Effect(ExternalEffect.OrchestratorConfigSet, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set orchestrator configuration", "Create or update the principal's orchestrator agent configuration (model, provider, budgets, idle eviction, system prompt).",
            "PUT /api/orchestrator/config — OrchestratorConfigEndpoints.Upsert", machinery: true),
        Effect(ExternalEffect.OrchestratorConfigDelete, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Reset orchestrator configuration", "Delete the principal's custom orchestrator agent configuration so shipped defaults apply again.",
            "DELETE /api/orchestrator/config — OrchestratorConfigEndpoints.Delete", machinery: true),

        // Story 34-10 (2026-11-26) — platform-owner pricing backfill re-run trigger.
        // Machinery (43-13): human-operated admin ops trigger behind PlatformOwnerAccess;
        // born .Governs-bound so 43-9's shrink-only ungoverned-route ratchet stays intact.
        Effect(ExternalEffect.PricingBackfillRun, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Run pricing backfill", "Run the idempotent pricing catalog and tenant-plan-assignment backfill (Story 34-10).",
            "POST /api/admin/pricing/backfill — AdminPricingBackfillEndpoint.Run", machinery: true),

        // release — a tenant member starts the release workflow. Machinery: a person's command;
        // publishing the release is gated separately by git.release.create.
        Effect(ExternalEffect.ReleaseRunStart, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Start a release", "Start the release workflow for one repository.",
            "POST /api/releases/start — ReleaseEndpoints.Start", machinery: true),

        // access flows — a tenant owner/admin answers an access request. Machinery: the
        // person IS the gate here; the access itself is gated by shell.open / user-data.access.
        Effect(ExternalEffect.AccessRequestDecide, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Answer an access request", "Approve or reject a server or user-data access request.",
            "POST /api/access/requests/{requestId}/decision — AccessEndpoints.Decide", machinery: true),
        // db flow — a tenant owner/admin approves or rejects a database step. Machinery: a
        // person's answer; the database work itself is gated by the effect:db.* keys.
        Effect(ExternalEffect.DbApprovalResume, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Answer a database approval", "Approve or reject a database step that the access table sent to a person.",
            "POST /api/adl/db-approval/resume — AdlEndpoints.ResumeDbApproval", machinery: true),
        // emergency-rollback (Story 41-31) — a tenant owner/admin approves or rejects rolling
        // production back. Machinery: a person's answer; the rollback itself is gated by
        // effect:deploy.rollback in the workflow.
        Effect(ExternalEffect.RollbackApprovalResume, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Answer a rollback approval", "Approve or reject an emergency rollback of production.",
            "POST /api/adl/rollback-approval/resume — RollbackEndpoints.ResumeApproval", machinery: true),
        // agent-run re-run — a tenant owner/admin re-runs an agent run held because the model
        // was not available to the key. Machinery: a person's own command; the agent work
        // itself is gated where the run was first dispatched.
        Effect(ExternalEffect.AgentRunRerun, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Re-run a held agent run", "Dispatch again an agent run held because the model was not available to the key. Also lifts the tenant's provider breakers held because the provider refused the account (tamma-desktop #897).",
            "POST /api/adl/agent-run/rerun — AdlEndpoints.RerunAgentRun", machinery: true),

        // project-setup flow — a tenant owner/admin starts setup and answers its conventions
        // wait. Machinery: a person's own command; the repository write is gated on
        // effect:git.project-setup.bootstrap.
        Effect(ExternalEffect.ProjectSetupStart, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Start project setup", "Start the project-setup workflow for one repository.",
            "POST /api/project-setup/start — ProjectSetupEndpoints.Start", machinery: true),
        Effect(ExternalEffect.ProjectSetupConventions, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Pick project conventions", "Answer project setup's conventions wait: template, edited text and environments, or cancel.",
            "POST /api/project-setup/conventions — ProjectSetupEndpoints.AnswerConventions", machinery: true),

        // The runner in a tenant's GitHub Actions job proves who it is with the job's GitHub OIDC
        // token and opens its live channel to the tenant's Orchestrator. Machinery: the runner's own
        // plumbing; what it asks over the channel is decided per action.
        Effect(ExternalEffect.RunnerChannelOpen, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Open runner channel", "Open the live channel between a run's runner and the tenant's Orchestrator.",
            "POST /api/runner/channel/session — RunnerChannelEndpoints.OpenSession", machinery: true),

        // GDPR audit B3 — a signed-in person erases their own account. Machinery: a person's
        // own data-subject right, never dial-governed.
        Effect(ExternalEffect.AccountSelfErase, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Delete own account", "Erase the caller's own account and personal data (GDPR right to erasure).",
            "DELETE /api/auth/me — AccountEndpoints.DeleteMe", reversible: false, machinery: true),

        // Issue #438 — a signed-in person edits their own profile or personal API keys from the
        // dashboard. Machinery: a person's own account settings, never dial-governed.
        Effect(ExternalEffect.AccountSelfProfileUpdate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update own profile", "Change the caller's own display name.",
            "PATCH /api/auth/me — AccountEndpoints.UpdateMe", machinery: true),
        Effect(ExternalEffect.AccountSelfApiKeyCreate, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Create own API key", "Mint a personal read-only API key for the caller in the active organization.",
            "POST /api/v1/me/keys — AccountEndpoints.CreateMyApiKey", machinery: true),
        Effect(ExternalEffect.AccountSelfApiKeyRevoke, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Revoke own API key", "Revoke one of the caller's own personal API keys.",
            "DELETE /api/v1/me/keys/{keyId:guid} — AccountEndpoints.RevokeMyApiKey", reversible: false, machinery: true),

        // Issue #440 — a tenant owner/admin sets whether model prompts and responses are kept
        // (masked, sealed with the tenant key) and for how long. Machinery: an org setting.
        Effect(ExternalEffect.ComplianceTranscriptPolicySet, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set transcript storage", "Turn masked, encrypted storage of model prompts and responses on or off and set its retention.",
            "PUT /api/v1/compliance/transcripts/policy — TranscriptEndpoints.PutPolicy", machinery: true),

        Effect(ExternalEffect.BillingWebhookReceive, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Receive Stripe webhook", "Process a Stripe-signed billing event.",
            "POST /api/v1/billing/stripe/webhook — Receive", machinery: true),
        Effect(ExternalEffect.BillingWebhookReplay, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Replay billing event", "Replay a stored billing event as a platform operator.",
            "POST /api/v1/admin/billing/webhook-events/{id:guid}/replay — Replay", machinery: true),
        Effect(ExternalEffect.BillingSubscriptionCheckout, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Create a subscription checkout session", "Create a subscription checkout session for the member tenant.",
            "POST /api/v1/orgs/{tenantId:guid}/billing/subscription/checkout — Checkout", machinery: true),
        Effect(ExternalEffect.BillingSubscriptionChangePlan, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Change the subscription plan", "Change the subscription plan for the member tenant.",
            "POST /api/v1/orgs/{tenantId:guid}/billing/subscription/change — ChangePlan", machinery: true),
        Effect(ExternalEffect.BillingSubscriptionCancel, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Cancel the subscription", "Cancel the subscription for the member tenant.",
            "POST /api/v1/orgs/{tenantId:guid}/billing/subscription/cancel — Cancel", machinery: true),
        Effect(ExternalEffect.BillingSubscriptionChangeSeats, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Update the subscription seat count", "Update the subscription seat count for the member tenant.",
            "POST /api/v1/orgs/{tenantId:guid}/billing/subscription/seats — ChangeSeats", machinery: true),
        Effect(ExternalEffect.WorkflowTenantStart, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Start a tenant workflow", "Start an allowlisted workflow for the caller's tenant.",
            "POST /api/workflows/definitions/{definitionId}/start — Start", machinery: true),
        Effect(ExternalEffect.GovernanceApprovalMemoryRemove, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Remove a remembered approval answer", "Stop a remembered answer to a tool approval from answering (policy administration — machinery, never dial-governed).",
            "DELETE /api/actions/approval-memory/{id:guid} — ActionAuthorizationEndpoints.RemoveApprovalMemory", machinery: true),

        Effect(ExternalEffect.OnboardingInstallationSettingsSet, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Set installation settings", "Set a GitHub App installation's default branch, auto-run and trigger labels (tenant configuration by a person — machinery, never dial-governed).",
            "PUT /api/v1/onboarding/installations/{installationId:long}/settings — InstallationSettingsEndpoints.Put", machinery: true),

        // The runner agent's other Claude Code tools (runner 1.21.0+), graded like Tamma
        // Desktop's action matrix, with two SaaS rules on top: no shipped descriptor is
        // AlwaysHuman (43-11 M6), so Desktop's 101 for a mode switch and a skill is 100; and
        // nothing runs on its own at dial 1, so Desktop's level 1 for agent.analyze is 5, as
        // for a file read. The site is the runner's PreToolUse hook, asked over the run's
        // channel and decided by RunnerToolApprovalHandler under the tenant's dial.
        Effect(ExternalEffect.WebFetch, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read a web page", "The agent reads a public web page (Claude Code's WebFetch).",
            "RunnerToolApprovalHandler — the runner agent's WebFetch, asked over the run's channel", min: 30),
        Effect(ExternalEffect.WebSearch, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Search the web", "The agent searches the web (Claude Code's WebSearch).",
            "RunnerToolApprovalHandler — the runner agent's WebSearch, asked over the run's channel", min: 15),
        Effect(ExternalEffect.AgentDelegate, ActionGroup.ModelInvocation, ActionRisk.Mutating, "Start a subagent", "The agent starts a subagent (Claude Code's Agent or Task). The subagent's own tool calls are each asked about.",
            "RunnerToolApprovalHandler — the runner agent's Agent/Task, asked over the run's channel", min: 35),
        Effect(ExternalEffect.AgentAnalyze, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Update the agent's plan", "The agent updates its own to-do or task list, or loads a tool's definition (TodoWrite, the Task list tools, ToolSearch).",
            "RunnerToolApprovalHandler — the runner agent's TodoWrite/Task list/ToolSearch, asked over the run's channel", min: 5),
        Effect(ExternalEffect.AgentModeSwitch, ActionGroup.PlanningAndAnalysis, ActionRisk.Mutating, "Switch the agent's mode", "The agent enters or leaves plan mode (EnterPlanMode, ExitPlanMode). A person decides below the top of the dial.",
            "RunnerToolApprovalHandler — the runner agent's EnterPlanMode/ExitPlanMode, asked over the run's channel", min: 100),
        Effect(ExternalEffect.ShellOpaque, ActionGroup.CommandExecution, ActionRisk.Command, "Run a command Tamma cannot read", "The agent runs a skill or slash command; what the skill's file runs is never seen. A person decides below the top of the dial.",
            "RunnerToolApprovalHandler — the runner agent's Skill/SlashCommand, asked over the run's channel", reversible: false, min: 100),
        // The dial never answers an agent's question (an approval carries no answer): the
        // Orchestrator routes it to a person by rule, so the level is the top of the dial.
        Effect(ExternalEffect.AgentAskPerson, ActionGroup.PlanningAndAnalysis, ActionRisk.ReadOnly, "Ask the person a question", "The agent asks the person a question (Claude Code's AskUserQuestion). The Orchestrator sends it to a person; the task waits for the answer.",
            "RunnerAgentQuestionHandler — the runner agent's AskUserQuestion, sent to the Orchestrator over the run's channel", min: 100),
        // In command-execution, not code-write as on Desktop (my call): a group threshold
        // sets every member, and code-write's members are file writes at 25, while these
        // files run commands Tamma never sees, like a shell call.
        Effect(ExternalEffect.AgentPermissionsWrite, ActionGroup.CommandExecution, ActionRisk.Mutating, "Change an agent's permissions", "The agent writes the files that decide what agents run unasked: hooks, permissions, subagents, skills, MCP server lists, Tamma's test command. A person decides below the top of the dial.",
            "CatalogDefaultToolLoopAutonomyGate — a file write graded by its path (FilePathScreen), for the server's tool loop and the runner agent", min: 100),

        // The shell reader's readings (Desktop's tamma-shell-reader, the same reader in both
        // products). A reading only raises a shell call: when its level is above the shell's
        // own, the call is graded as one of these at the reading's level, and the catalog
        // level is a floor. Desktop's 101 is applied at run time (always a person); no shipped
        // descriptor is AlwaysHuman (43-11 M6), so the floor is 100. shell.run's floor is 5: its
        // level is the reader's, so a floor of the shell's own (80) would grade a reading at 60 as 80.
        Effect(ExternalEffect.ShellRun, ActionGroup.CommandExecution, ActionRisk.Command, "Run a command the reader graded", "A shell command the shell reader graded above the shell's own level; its level is the reader's.",
            "ShellReadingGate — the runner agent's Bash, read by the shell reader as shell.run", reversible: false, min: 5),
        Effect(ExternalEffect.ShellInvalid, ActionGroup.CommandExecution, ActionRisk.Command, "Run a command no shell accepts", "A shell command no shell accepts (an unclosed quote, a missing command). A person decides at every dial.",
            "ShellReadingGate — the runner agent's Bash, read by the shell reader as shell.invalid", reversible: false, min: 100),
        Effect(ExternalEffect.ShellOversize, ActionGroup.CommandExecution, ActionRisk.Command, "Run a command too large to read", "A shell command past what the reader reads in one decision. A person decides at every dial.",
            "ShellReadingGate — the runner agent's Bash, read by the shell reader as shell.oversize", reversible: false, min: 100),
        Effect(ExternalEffect.FsReadOutside, ActionGroup.CodeRead, ActionRisk.ReadOnly, "Read a file outside the run", "A shell command reads a file outside the run's folders.",
            "ShellReadingGate — the runner agent's Bash, read by the shell reader as fs.read.outside", min: 90),

        // ── automation (27) — EscalatableToHuman=false for the whole plane ────

        Automation(BackgroundActor.HourlyAnalyticsRollupScheduler, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Hourly analytics rollup", "Rolls up analytics hourly.",
            "Tamma.ElsaServer.Workflows.HourlyAnalyticsRollupScheduler"),
        Automation(BackgroundActor.TenantCleanupRequestedTrigger, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Tenant cleanup trigger", "Starts tenant cleanup workflows on request events.",
            "Tamma.ElsaServer.Workflows.TenantCleanupRequestedTrigger", reversible: false),
        Automation(BackgroundActor.TenantDeleteRequestedTrigger, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Tenant delete trigger", "Starts tenant delete workflows on request events.",
            "Tamma.ElsaServer.Workflows.TenantDeleteRequestedTrigger", reversible: false),
        Automation(BackgroundActor.WorkflowSeeder, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Workflow seeder", "Seeds Elsa workflow definitions at startup.",
            "Tamma.ElsaServer.WorkflowSeeder"),
        // Story 41-30 — the tenant-aware scheduled-trigger seam. Mutating at
        // Min (the ProviderSettingsStorePrimingService precedent for risk
        // honesty + the behaviour-preserving default rule): the service
        // writes ledger/registry rows and STARTS workflows, but every
        // workflow it dispatches is separately governed by that workflow's
        // own catalog members — the dial governs the dispatched work, not
        // the dispatcher (story 41-30 "Autonomy behavior"). Ships
        // Enabled=false (AC9), so cataloguing it changes nothing at runtime.
        Automation(BackgroundActor.TenantScheduledTriggerService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Tenant scheduled-trigger service", "Fires tenant-scoped scheduled workflow dispatches at most once per (tenant, trigger, window).",
            "Tamma.ElsaServer.Workflows.TenantScheduledTriggerService"),
        // 2026-08-18 — new members, autonomous-loop liveness. Mutating at Min for the
        // same reason as TenantScheduledTriggerService: the watchdog only DISPATCHES
        // adl-orchestrator, whose own work is separately governed by that workflow's
        // catalog members, and it re-arms with the config the loop was already running.
        Automation(BackgroundActor.AdlLoopWatchdogService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "ADL loop watchdog", "Detects a stopped autonomous loop and re-arms adl-orchestrator with its live config.",
            "Tamma.ElsaServer.Workflows.AdlLoopWatchdogService"),
        // Destructive + irreversible: it CANCELS workflow instances. Only ever instances
        // a host crash already stranded mid-execution (Running/Executing, no bookmark,
        // stale past the window) — but a cancel cannot be undone, so it is catalogued
        // honestly rather than as a sweeper.
        Automation(BackgroundActor.OrphanedCycleRecoveryService, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Orphaned cycle recovery", "Terminates cycle instances a crash left mid-execution so they stop holding an ADL concurrency slot.",
            "Tamma.ElsaServer.Workflows.OrphanedCycleRecoveryService", reversible: false),
        Automation(BackgroundActor.PoolWarmupService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Pool warmup", "Warms tenant connection pools.",
            "Tamma.Api.Services.PoolWarmupService"),
        Automation(BackgroundActor.WorkflowSyncService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Workflow sync", "Synchronizes workflow definitions.",
            "Tamma.Api.Services.WorkflowSyncService"),
        Automation(BackgroundActor.ChannelOutboxSweeper, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Channel outbox sweeper", "Drains the channel outbox.",
            "Tamma.Api.Services.Channels.ChannelOutboxSweeper"),
        Automation(BackgroundActor.SecretAutoRotationScheduler, ActionGroup.Secrets, ActionRisk.Mutating, "Secret auto-rotation scheduler", "Schedules automatic secret rotations.",
            "Tamma.Api.Services.Secrets.Rotation.SecretAutoRotationScheduler",
            sensitive: SensitiveActionCatalog.SecretRotateStarted),
        Automation(BackgroundActor.RetireSweep, ActionGroup.Secrets, ActionRisk.Mutating, "Secret retire sweep", "Retires superseded secret versions (periodic fallback for the platform-task path).",
            "Tamma.Api.Services.Secrets.Rotation.RetireSweepHostedService",
            sensitive: SensitiveActionCatalog.SecretVersionRevoked),
        Automation(BackgroundActor.EngineRegistryHeartbeatService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Engine registry heartbeat", "Heartbeats engine registrations.",
            "Tamma.Api.Services.Engine.Lifecycle.EngineRegistryHeartbeatService"),
        Automation(BackgroundActor.TenantStatusInvalidationListener, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Tenant status invalidation listener", "Fans out tenant status cache invalidations (FACTORY-registered hosted service — null ImplementationType; flagged for 43-8's registration sweep).",
            "Tamma.Api.Services.TenantStatus.TenantStatusInvalidationListener"),
        // ReadOnly: primes an in-process snapshot from a DB read at startup —
        // it writes nothing anywhere (Epic 46 review F1).
        Automation(BackgroundActor.ProviderSettingsStorePrimingService, ActionGroup.PlatformAutomation, ActionRisk.ReadOnly, "Provider settings store primer", "Primes the provider-settings snapshot before the host serves traffic (fail-soft; the lazy TTL refresh is the fallback).",
            "Tamma.Api.Services.Providers.ProviderSettingsStorePrimingService"),
        Automation(BackgroundActor.EntitlementCacheInvalidationListener, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Entitlement cache invalidation listener", "Fans out entitlement cache invalidations.",
            "Tamma.Api.Services.Pricing.EntitlementCacheInvalidationListener"),
        Automation(BackgroundActor.ConventionStoreSeeder, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Convention store seeder", "Seeds convention templates at startup.",
            "Tamma.Api.Services.Conventions.ConventionStoreSeeder"),
        Automation(BackgroundActor.ProviderSessionCleanupService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Provider session cleanup", "Cleans up expired provider sessions.",
            "Tamma.Api.Services.Providers.ProviderSessionCleanupService"),
        Automation(BackgroundActor.TaskQueueProcessor, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Task queue processor", "Processes queued background tasks.",
            "Tamma.Api.Services.TaskQueue.TaskQueueProcessor"),
        Automation(BackgroundActor.OutboxSlackSender, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Outbox Slack sender", "Sends queued Slack notifications.",
            "Tamma.Api.Services.Notifications.OutboxSlackSender", reversible: false),
        Automation(BackgroundActor.OutboxSmtpSender, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Outbox SMTP sender", "Sends queued email.",
            "Tamma.Api.Services.Email.OutboxSmtpSender", reversible: false),
        Automation(BackgroundActor.AuditChainCheckpointScheduler, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Audit chain checkpoint scheduler", "Writes audit-chain checkpoints.",
            "Tamma.Api.Services.Audit.AuditChainCheckpointScheduler"),
        Automation(BackgroundActor.RevealTokenSweeper, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Reveal token sweeper", "Expires stale secret-reveal tokens.",
            "Tamma.Api.Services.Secrets.Reveal.RevealTokenSweeper"),
        Automation(BackgroundActor.NotificationDispatcher, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Alert notification dispatcher", "Dispatches alert notifications.",
            "Tamma.Api.Services.Alerts.NotificationDispatcher"),
        Automation(BackgroundActor.BuiltInAlertRuleSeeder, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Built-in alert rule seeder", "Seeds built-in alert rules at startup.",
            "Tamma.Api.Services.Alerts.Rules.BuiltInAlertRuleSeeder"),
        Automation(BackgroundActor.AlertRuleEvaluator, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Alert rule evaluator", "Evaluates alert rules on a cadence.",
            "Tamma.Api.Services.Alerts.Rules.AlertRuleEvaluator"),
        Automation(BackgroundActor.AuditProjector, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Audit projector", "Projects sensitive-action audit rows from events.",
            "Tamma.Api.Services.Audit.AuditProjectorBackgroundService"),
        Automation(BackgroundActor.ActionCatalogStartupValidator, ActionGroup.PlatformAutomation, ActionRisk.ReadOnly, "Action-catalog startup validator", "Boot-time fail-loud check that the tool vocabularies agree with the action catalog (Story 43-4); mutates nothing — it can only refuse to start the Tamma.Api host.",
            "Tamma.Api.Services.Actions.ActionCatalogStartupValidator"),
        // ReadOnly: primes the action-assignments policy snapshot from one CP
        // read at startup — writes nothing (the ProviderSettingsStorePrimingService
        // risk-honesty precedent; Story 43-5).
        Automation(BackgroundActor.GovernancePolicySnapshotPrimingService, ActionGroup.PlatformAutomation, ActionRisk.ReadOnly, "Governance policy snapshot primer", "Primes the action-assignments policy snapshot before the host serves traffic (fail-soft; the lazy TTL refresh is the fallback).",
            "Tamma.Api.Services.Actions.GovernancePolicySnapshotPrimingService"),
        Automation(BackgroundActor.PlatformTaskWorker, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Platform task worker", "Drains the platform task queue (one task at a time per process; RunOnStartup ships false).",
            "Tamma.Api.Services.PlatformTasks.PlatformTaskWorker"),
        // Epic 31 P2 — the two platform-plane hosted services the P2 swap added.
        // ReadOnly: the invalidator only evicts a process-local in-memory cache
        // (the ProviderSettingsStorePrimingService risk-honesty precedent).
        Automation(BackgroundActor.PlatformDriverCacheInvalidator, ActionGroup.PlatformAutomation, ActionRisk.ReadOnly, "Platform driver-cache invalidator", "Evicts cached platform drivers on CREDENTIAL_ROTATED / DISCONNECTED / SWITCH_ORG platform events (Story 31-2's designed subscriber, built in Epic 31 P2). Process-local in-memory eviction only.",
            "Tamma.Api.Services.Platforms.PlatformDriverCacheInvalidator"),
        Automation(BackgroundActor.GitHubInstallationBridgeBackfill, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "GitHub installation bridge backfill", "One-shot startup sweep bridging tenant-linked github_installations rows into tenant_platform_installations (Epic 31 P2 seam-14 registry unification); idempotent, so re-runs are no-ops.",
            "Tamma.Api.Services.Platforms.GitHubInstallationBridgeBackfillService"),
        // Epic 31 P3 (DG-5) — the CI completion poller. Mutating: it resumes
        // suspended workflow instances (idempotent — a burned bookmark 404s).
        Automation(BackgroundActor.CiCompletionPoller, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "CI completion poller", "Polls suspended CI-result waits' run status through the resolved platform driver and resumes the bookmark on completion (Epic 31 P3 DG-5); before it only the 30m timeout ended a CI wait. Idempotent against the timeout race.",
            "Tamma.Api.Services.Ci.CiCompletionPollerService"),
        // Story 40-3b — the agent-run wait reconciler. Mutating: it resumes suspended
        // agent-run waits (through the webhook's resumer — a burned bookmark 404s) and marks
        // never-completed rows timed_out.
        Automation(BackgroundActor.AgentRunWaitReconciler, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Agent-run wait reconciler", "Recovers agent-run waits whose completion webhook never arrived: polls the run through the mediated discover call and resumes finished ones exactly once (Story 40-3b); marks waits with no completion past the limit timed_out.",
            "Tamma.Api.Services.AgentDispatch.AgentRunWaitReconciler"),
        // Story 39-17 — Orchestrator Agent host (Enabled=false by default until explicitly turned on).
        Automation(BackgroundActor.OrchestratorAgentHost, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Orchestrator agent host", "Manages long-running per-tenant orchestrator agent instances (start-on-demand, idle eviction, graceful shutdown; ships Enabled=false by default — Story 39-17).",
            "Tamma.Api.Services.Orchestrator.OrchestratorAgentHost"),
        // Destructive + irreversible: it DELETES workflow instances. Only Desktop-pool runs
        // idle past the privacy retention window (default 48h); deletion is the point.
        Automation(BackgroundActor.DesktopCellRetentionService, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Desktop run retention", "Deletes Desktop-pool workflow instances, bookmarks and execution logs once a run has been idle past the retention window (default 48 hours).",
            "Tamma.ElsaServer.BrainCell.DesktopCellRetentionService", reversible: false),
        // Mutating: it ends live connections and writes an audit event. The client can
        // reconnect, and the reconnect is checked like any other request.
        Automation(BackgroundActor.LiveConnectionGuard, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Live connection guard", "Closes the open live connections of accounts that have been deactivated or deleted.",
            "Tamma.Api.Auth.LiveConnectionGuard"),
        // Mutating + irreversible: it ends runs (cancels the instances and their children) that
        // no client came back to. It deletes nothing; the ended run stays readable.
        Automation(BackgroundActor.BrainCellParkedRunService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Parked run deadline", "Ends brain-cell runs parked at a client step with no activity past the deadline (default 24 hours), with their child runs.",
            "Tamma.ElsaServer.BrainCell.BrainCellParkedRunService", reversible: false),
        // Mutating + irreversible: it resumes waiting document-decision gates, but only with an
        // answer a decider already gave (and the gate accepted as its first answer).
        Automation(BackgroundActor.EarlyDocumentDecisionSweep, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Saved decision delivery", "Resumes a waiting document-decision gate with the answer already saved for it, when an engine process stopped before resuming it.",
            "Tamma.ElsaServer.Handlers.EarlyDocumentDecisionSweep", reversible: false),
        Automation(BackgroundActor.PublishedPromptRefresher, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Prompt store refresh", "Reads the signed prompt store and keeps its last good set of prompts.",
            "Tamma.Api.Services.PromptStore.Published.PublishedPromptRefresher"),
        Automation(BackgroundActor.BrainCellOverdueTimerService, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Brain cell timer reconciliation", "Reconciles pending receipts and overdue delay deadlines across brain cells sharing a pool database.",
            "Tamma.ElsaServer.BrainCell.BrainCellOverdueTimerService", reversible: false),
        Automation(BackgroundActor.SingleFireScheduler, ActionGroup.PlatformAutomation, ActionRisk.Mutating, "Single-fire scheduler", "Runs scheduled workflow timers and drains active tasks during host shutdown.",
            "Tamma.ElsaServer.Scheduling.SingleFireScheduler", reversible: false),
        Automation(BackgroundActor.BrainCellSeatErasureMaintenanceService, ActionGroup.PlatformAutomation, ActionRisk.Destructive, "Seat erasure maintenance", "Runs the scheduled second cleanup pass and expires completed marks.",
            "Tamma.ElsaServer.BrainCell.BrainCellSeatErasureMaintenanceService", reversible: false),

        // ── platform-task (8) — all platform-automation ──────────────────────

        Task(PlatformTaskKind.RetireSecretVersion, ActionRisk.Mutating, "Retire secret version", "Retires a superseded secret version.",
            "Tamma.Api.Services.Secrets.Rotation.RetireSecretVersionTaskHandler",
            sensitive: SensitiveActionCatalog.SecretVersionRevoked),
        Task(PlatformTaskKind.ActivateScheduledPlan, ActionRisk.Mutating, "Activate scheduled plan", "Activates a scheduled pricing plan version.",
            "Tamma.Api.Services.Provisioning.ActivateScheduledPlanTaskHandler"),
        Task(PlatformTaskKind.MoveTenant, ActionRisk.Mutating, "Move tenant", "Moves a tenant between pool databases.",
            "Tamma.Api.Services.Provisioning.MoveTenantTaskHandler",
            sensitive: SensitiveActionCatalog.TenantMoveRequested),
        Task(PlatformTaskKind.ProvisionTenant, ActionRisk.Mutating, "Provision tenant (Cranl)", "Runs the Cranl provisioning workflow for a tenant.",
            "Tamma.Api.Services.Provisioning.CranlProvisionPlatformTaskHandler"),
        Task(PlatformTaskKind.ProvisionTenantV2, ActionRisk.Mutating, "Provision tenant (V2 saga)", "Runs the V2 tenant provisioning saga.",
            "Tamma.Api.Services.Provisioning.V2.ProvisionTenantV2TaskHandler"),
        Task(PlatformTaskKind.DeprovisionTenant, ActionRisk.Destructive, "Deprovision tenant", "Tears down a tenant's Cranl-minted infrastructure.",
            "Tamma.Api.Services.Provisioning.CranlDeprovisionPlatformTaskHandler", reversible: false),
        Task(PlatformTaskKind.BillingWebhookFollowup, ActionRisk.Mutating, "Billing webhook follow-up", "Processes deferred billing webhook work.",
            "Tamma.Api.Services.Billing.BillingWebhookFollowupTaskHandler"),
        Task(PlatformTaskKind.CreateBillingCustomer, ActionRisk.Mutating, "Create billing customer", "Creates the billing-provider customer for a tenant.",
            "Tamma.Api.Services.Billing.Tasks.CreateBillingCustomerTaskHandler",
            sensitive: SensitiveActionCatalog.BillingCustomerCreated),
        Task(PlatformTaskKind.BillingMeterFlush, ActionRisk.Mutating, "Flush billing meter events", "Flushes buffered platform-token meter events to Stripe Billing Meters (Story 35-3).",
            "Tamma.Api.Services.Billing.MeterEventFlushTaskHandler"),
        Task(PlatformTaskKind.BillingUsageReconcile, ActionRisk.ReadOnly, "Reconcile billing usage", "Compares local per-tenant usage rollups against Stripe Billing Meter summaries and emits drift alerts (Story 35-3).",
            "Tamma.Api.Services.Billing.UsageReconciliationTaskHandler"),
        Task(PlatformTaskKind.BillingDunningAdvance, ActionRisk.Mutating, "Advance billing dunning", "Advances a tenant's failed-payment dunning stage on schedule through grace to suspension (Story 35-8).",
            "Tamma.Api.Services.Billing.DunningAdvanceTaskHandler"),
    };
}
