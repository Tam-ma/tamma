namespace Tamma.Core.Debugging;

/// <summary>
/// The senior-engineer checklist for a debugging fix, shared by the SaaS <c>debugging</c>
/// workflow (the fix run's receipt) and the Desktop <c>desktop-debug</c> flow (its fix and
/// verify stages), so both ask for the same evidence.
///
/// <para>Each check is reported with a status: <c>done</c> or <c>failed</c> (it ran, with at
/// least one command), <c>unavailable</c> (the project has no such signal, e.g. no traces) or
/// <c>not_applicable</c> (e.g. a static site has no stored data). A must-run check has to be
/// <c>done</c> or <c>failed</c>.</para>
/// </summary>
public static class DebugChecklist
{
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Unavailable = "unavailable";
    public const string NotApplicable = "not_applicable";

    /// <summary>The statuses a check may carry.</summary>
    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        Done, Failed, Unavailable, NotApplicable,
    };

    /// <summary>
    /// The fix: a loud, handled failure at the root cause; the log line that would have shown
    /// the bug; a trace or metric if the path needed one; the regression test; tests for the
    /// failure path.
    /// </summary>
    public static readonly IReadOnlyList<string> FixReport = new[]
    {
        "error_handling", "logging", "tracing", "regression_test", "failure_path_tests",
    };

    /// <summary>The fix checks that must have run.</summary>
    public static readonly IReadOnlyList<string> FixMustRun = new[]
    {
        "error_handling", "logging", "regression_test", "failure_path_tests",
    };

    /// <summary>
    /// After the fix: the reproduction passes; the logs again (the error is gone, no new noise,
    /// no secrets); the data (no corrupted records left); the trace shows the fixed path.
    /// </summary>
    public static readonly IReadOnlyList<string> VerifyReport = new[] { "repro", "logs", "data", "traces" };

    /// <summary>The verify checks that must have run.</summary>
    public static readonly IReadOnlyList<string> VerifyMustRun = new[] { "repro", "logs" };

    /// <summary>
    /// The testing-pipeline auto-fix (failing tests, lint, coverage or security findings that CI
    /// reported): fix each issue at its cause, keep error handling and logging sound, cover the
    /// change with tests, and run the checks that reported the issues again.
    /// </summary>
    public static readonly IReadOnlyList<string> QualityFixReport = new[]
    {
        "fix_issues", "error_handling", "logging", "tests", "rerun_checks",
    };

    /// <summary>The quality-fix checks that must have run.</summary>
    public static readonly IReadOnlyList<string> QualityFixMustRun = new[] { "fix_issues", "rerun_checks" };

    /// <summary>Ways a fix hides the symptom instead of removing its cause. Any one rejects the fix.</summary>
    public static readonly IReadOnlySet<string> MaskingCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "catch_all",          // a broad catch / error swallow around the failing path
        "disabled_feature",   // the feature, route or flag that fails is turned off
        "skipped_test",       // a test is skipped, deleted or excluded
        "weakened_test",      // an assertion is loosened so it no longer checks the behaviour
        "symptom_suppressed", // the error, log or status is hidden without fixing the cause
    };

    /// <summary>One sentence per check, used in the runner's instructions.</summary>
    public static readonly IReadOnlyDictionary<string, string> Describe = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["error_handling"] = "where the failure starts, make it loud and handled; never swallow it, catch everything or turn the feature off",
        ["logging"] = "add the log line that would have shown this bug, with the project's own logger; ids, counts and error codes, no secrets or user data",
        ["tracing"] = "add a trace span or metric where the path had none and needed one, with the project's own tools",
        ["regression_test"] = "a regression test that fails without the fix and passes with it",
        ["failure_path_tests"] = "tests for the failure path: the error is raised, handled and logged",
        ["repro"] = "run the reproduction (the regression test or the failing tests) again: it passes now",
        ["logs"] = "read the logs of the test run again: the error is gone, no new noise, no secrets",
        ["data"] = "check the stored data the path touches: no corrupted records are left",
        ["traces"] = "the trace shows the fixed path",
        ["fix_issues"] = "fix each listed issue at its cause; name the files you changed and why",
        ["tests"] = "add or update tests for the behaviour you changed",
        ["rerun_checks"] = "run the project's tests and every check that reported an issue (linter, coverage, security audit) again: they pass",
    };
}
