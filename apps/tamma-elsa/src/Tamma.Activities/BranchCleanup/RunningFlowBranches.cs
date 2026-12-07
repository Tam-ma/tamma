using System.Globalization;
using System.Text.Json;
using Tamma.Core.Git;

namespace Tamma.Activities.BranchCleanup;

/// <summary>
/// The inputs of the flows running right now, used to tell whether a branch is in use.
/// A branch is in use when a running flow:
/// <list type="bullet">
///   <item>has an input equal to the branch name; or</item>
///   <item>runs on the same repository for the same issue number the branch name carries; or</item>
///   <item>runs on the same repository with an issue number, and the branch name carries
///     none (unsure, so keep).</item>
/// </list>
/// </summary>
public sealed class RunningFlowBranches
{
    private readonly IReadOnlyList<IReadOnlyDictionary<string, string?>> _inputs;

    public RunningFlowBranches(IEnumerable<IReadOnlyDictionary<string, string?>> inputs)
    {
        _inputs = inputs.ToList();
    }

    /// <summary>Build from raw Elsa workflow inputs (values may be strings, numbers or
    /// <see cref="JsonElement"/>s).</summary>
    public static RunningFlowBranches FromRawInputs(IEnumerable<IDictionary<string, object>?> rawInputs)
        => new(rawInputs
            .Where(d => d is not null)
            .Select(d => (IReadOnlyDictionary<string, string?>)d!
                .ToDictionary(kv => kv.Key, kv => AsString(kv.Value), StringComparer.OrdinalIgnoreCase)));

    public bool Uses(string repository, string branchName)
    {
        var branchIssue = TammaBranchNames.IssueNumber(branchName);
        foreach (var input in _inputs)
        {
            if (input.Values.Any(v => string.Equals(v, branchName, StringComparison.Ordinal)))
                return true;

            if (!input.TryGetValue("repository", out var repo)
                || !string.Equals(repo?.Trim(), repository.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!input.TryGetValue("issueNumber", out var rawIssue) || string.IsNullOrWhiteSpace(rawIssue))
                continue;
            if (branchIssue is null)
                return true;
            if (int.TryParse(rawIssue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var issue)
                && issue == branchIssue)
                return true;
        }
        return false;
    }

    private static string? AsString(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
        JsonElement => null,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };
}
