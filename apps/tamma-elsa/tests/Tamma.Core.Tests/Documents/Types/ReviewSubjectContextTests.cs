using System.Linq;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Story 41-17A — a diff review must be a review of the change it was asked about. The binding passes
/// the subject it asked for as validation context; a reply that names another repository, pull request
/// or commit fails <c>SUBJECT_MISMATCH</c> and goes back for repair. Without context the rule is off.
/// </summary>
[TestFixture]
public class ReviewSubjectContextTests
{
    private static readonly ReviewDocumentType Type = new();

    private static string Review(string subjectJson) =>
        $$"""{"subject":{{subjectJson}},"decision":"approve","summary":"clean","issues":[]}""";

    private static string Context(string subjectJson) => $$"""{"expectedSubject":{{subjectJson}}}""";

    private static DocumentValidationResult Validate(string review, string context)
    {
        using var doc = JsonDocument.Parse(review);
        return Type.ValidateWithContext(doc.RootElement, context);
    }

    private const string Asked = """{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"9f2c1ab"}""";

    [TestCase("""{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"9f2c1ab"}""")]
    [TestCase("""{"kind":"diff","repository":"https://github.com/Acme/Shop.git","prNumber":42,"commitSha":"9F2C1AB"}""")]
    public void TheSubjectAskedFor_Passes(string subject)
        => Validate(Review(subject), Context(Asked)).IsValid.Should().BeTrue();

    [TestCase("""{"kind":"diff","repository":"acme/other","prNumber":42,"commitSha":"9f2c1ab"}""", "repository")]
    [TestCase("""{"kind":"diff","repository":"http://gitea:3000/acme/shop","prNumber":42,"commitSha":"9f2c1ab"}""", "repository")]
    [TestCase("""{"kind":"diff","repository":"acme/shop","prNumber":43,"commitSha":"9f2c1ab"}""", "pull request")]
    [TestCase("""{"kind":"diff","repository":"acme/shop","commitSha":"9f2c1ab"}""", "pull request")]
    [TestCase("""{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"aaaa111"}""", "commit")]
    [TestCase("""{"kind":"diff","repository":"acme/shop","prNumber":42}""", "commit")]
    [TestCase("""{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"plan"}""", "diff")]
    public void AnotherChange_FailsSubjectMismatch_NamingWhatDiffers(string subject, string what)
    {
        var result = Validate(Review(subject), Context(Asked));

        result.IsValid.Should().BeFalse();
        var mismatch = result.Violations.Where(v => v.Code == ReviewDocumentType.SubjectMismatch).ToList();
        mismatch.Should().ContainSingle();
        mismatch[0].Message.Should().Contain(what);
    }

    [Test]
    public void AnAskedSubjectWithoutACommit_DoesNotRequireOne()
        => Validate(
                Review("""{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"9f2c1ab"}"""),
                Context("""{"kind":"diff","repository":"acme/shop","prNumber":42}"""))
            .IsValid.Should().BeTrue();

    [TestCase("")]
    [TestCase("{}")]
    [TestCase("not json")]
    [TestCase("""{"expectedSubject":"x"}""")]
    public void WithoutAReadableContext_TheRuleIsOff(string context)
        => Validate(Review("""{"kind":"diff","repository":"acme/other","prNumber":7}"""), context)
            .IsValid.Should().BeTrue();

    [Test]
    public void TheContextFreeRules_StillApply()
    {
        var review = """{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"9f2c1ab"},"decision":"approve","summary":"s","issues":[{"severity":"critical","category":"security","description":"injection","suggestedFix":"bind it"}]}""";

        Validate(review, Context(Asked)).Violations.Select(v => v.Code)
            .Should().Contain(ReviewDocumentType.ApproveWithBlockingIssues)
            .And.NotContain(ReviewDocumentType.SubjectMismatch);
    }
}
