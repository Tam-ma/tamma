using System.Text.Json.Nodes;
using FluentAssertions;

namespace Tamma.FlowRunner.Tests;

/// <summary>Runs the tool in process and reads its JSON lines.</summary>
internal static class Runner
{
    public static Task<(int Code, string Out, string Err)> RunAsync(params string[] args) => RunAsync(args, stdin: "");

    public static async Task<(int Code, string Out, string Err)> RunAsync(string[] args, string stdin)
    {
        using var input = new StringReader(stdin);
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var code = await Program.RunAsync(args, input, output, error, timeout.Token);
        return (code, output.ToString(), error.ToString());
    }

    public static List<JsonObject> Lines(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

    public static string Type(JsonObject e) => e["type"]!.GetValue<string>();

    public static IEnumerable<string> Types(IEnumerable<JsonObject> events) => events.Select(Type);

    public static void FinishedNormally(List<JsonObject> events)
    {
        var end = events.Last();
        end["status"]!.GetValue<string>().Should().Be("finished");
        end["detail"]!.GetValue<string>().Should().Be("complete");
        events.Should().NotContain(e => Type(e) == "stub.undeclared");
        events.Select(e => e["decision"]?["body"]?["kind"]?.GetValue<string>()).Should().NotContain("escalation");
    }
}
