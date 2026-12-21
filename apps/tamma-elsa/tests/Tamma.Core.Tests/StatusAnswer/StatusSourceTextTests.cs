using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.StatusAnswer;

namespace Tamma.Core.Tests.StatusAnswer;

[TestFixture]
public sealed class StatusSourceTextTests
{
    private static string Text(string json) =>
        string.Join('\n', StatusSourceText.Document(json).Select(s => $"{s.Heading}: {s.Text}"));

    [Test]
    public void Only_state_role_and_type_fields_are_reworded()
    {
        Text("""
            {"branch":"release-candidate","variable":"DB_HOST","code":"  indented_line","names":["blue-green","RunTests"],
             "steps":[{"status":"in_progress","assignedRole":"tech_writer","type":"unit-test","package":"left-pad"}]}
            """).Should().Be("""
            Branch: release-candidate
            Variable: DB_HOST
            Code:   indented_line
            Names: - blue-green
            - RunTests
            Steps: - Status: In progress
              Assigned role: Tech writer
              Type: Unit test
              Package: left-pad
            """);
    }

    [TestCase("apiKey")]
    [TestCase("api_key")]
    [TestCase("x-api-key")]
    [TestCase("password")]
    [TestCase("DB_PASSWORD")]
    [TestCase("secret")]
    [TestCase("clientSecret")]
    [TestCase("token")]
    [TestCase("accessToken")]
    [TestCase("connectionString")]
    public void The_value_of_a_key_that_names_a_credential_is_hidden(string key)
    {
        Text("""{"KEY":"plainvalue","env":{"KEY":"plainvalue","deep":[{"KEY":{"value":"plainvalue"}}]}}""".Replace("KEY", key))
            .Should().NotContain("plainvalue").And.NotContain("]]").And.Contain("[REDACTED]");
        using var data = JsonDocument.Parse($"{{\"{key}\":\"plainvalue\"}}");
        StatusSourceText.Fields(data.RootElement.EnumerateObject().Select(p => (p.Name, p.Value)))
            .Should().ContainSingle().Which.Text.Should().Be("[REDACTED]");
    }

    [Test]
    public void Keys_that_only_sound_like_credentials_keep_their_values() =>
        Text("""{"tokens":1200,"tokenLimit":5000,"tokenCount":7,"secretary":"Sam","passwordRules":"12 characters","usage":{"tokens":{"input":5}}}""")
            .Should().ContainAll("1200", "5000", "7", "Sam", "12 characters", "Input: 5").And.NotContain("[REDACTED]");

    [Test]
    public void A_body_that_cannot_be_read_is_withheld() => Text("{password: plainvalue").Should().NotContain("plainvalue").And.Contain("withheld");

    [Test]
    public void Text_redacted_twice_stays_as_it_was() =>
        Text("""{"notes":"token: plainvalue, then more"}""").Should().Be("Notes: token: [REDACTED], then more");
}
