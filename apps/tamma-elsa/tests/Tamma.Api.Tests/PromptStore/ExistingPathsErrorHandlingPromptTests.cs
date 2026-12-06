using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Auth;

namespace Tamma.Api.Tests.PromptStore;

/// <summary>
/// Port of Tamma Desktop #550. A benchmark run scoped error handling to the new code only and
/// marked logging "n/a" because the project had no logger, so an existing load function in a
/// file the change edited kept swallowing an unreadable saved file. The plan, self-review and
/// diff-review prompts now ask about the existing code the change edits or relies on, name
/// swallowed errors there, and do not take a missing logger as a reason to report nothing.
/// </summary>
[TestFixture]
public class ExistingPathsErrorHandlingPromptTests
{
    private const string Touched = "the existing code the change edits or relies on";
    private const string NoLoggerIsNoReason = "\"The project has no logger\" alone is no reason to report nothing";

    private static string Body(string role, string action) =>
        SystemPrompts.GetRoleAction(role, action)?.Template
        ?? throw new AssertionException($"no shipped prompt for {role}/{action}");

    [Test]
    public void ThePlan_AsksAboutTheExistingPaths_AndNamesSwallowedErrors()
    {
        var plan = Body("developer", "plan-implementation");
        plan.Should().Contain(Touched)
            .And.Contain("Name each swallowed error on those paths")
            .And.Contain(NoLoggerIsNoReason)
            // The design fields the plan parser reads are still there.
            .And.Contain("\"errorHandling\":").And.Contain("\"logging\":");
    }

    [Test]
    public void TheSelfReview_ChecksTheExistingPaths_AndHasAnErrorHandlingCategory()
    {
        var review = Body("developer", "self-review");
        review.Should().Contain(Touched)
            .And.Contain("no error is swallowed on those paths")
            .And.Contain("bug|security|safety|error-handling|performance|convention|test-coverage")
            .And.Contain("\"decision\": \"APPROVE|REQUEST_CHANGES\"");
    }

    [TestCase("senior_developer")]
    [TestCase("developer")]
    public void TheDiffReview_FlagsSwallowedErrorsOnTouchedPaths_UnderErrorHandling(string role)
    {
        var review = Body(role, "code-review");
        review.Should().Contain("Flag each swallowed error there")
            .And.Contain("\"the project has no logger\" is no reason to report nothing")
            .And.Contain("bug|security|safety|error-handling|performance|convention|test-coverage")
            // The JSON reply block the review parsers read is still there.
            .And.Contain("\"decision\": \"APPROVE|REQUEST_CHANGES\"");
    }
}
