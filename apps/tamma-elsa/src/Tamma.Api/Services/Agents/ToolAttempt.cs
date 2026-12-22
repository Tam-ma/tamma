using System.Text;
using System.Text.Json;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// What one tool-loop attempt did, so another provider can carry on from it (port of
/// tamma-desktop #621). The tools that may have changed something (port of #598), whether any
/// call may have reached outside the workspace (sticky: it survives the step cap), the files it
/// wrote, and each tool call with the first line of its result. A call is noted before it runs,
/// so one that started and never finished still counts. Never holds a file's content or a raw
/// argument: only the tool, a path or a git subcommand, and, for a call that may change
/// something, the redacted first line of its result (a read's output is never kept).
/// </summary>
public sealed class ToolAttempt
{
    /// <summary>Most tool calls kept in the record.</summary>
    public const int MaxSteps = 64;

    /// <summary>Most changed files named in the record.</summary>
    public const int MaxFiles = 50;

    private const int MaxLineChars = 200;

    private readonly List<string> _changedTools = new();
    private readonly List<string> _changedFiles = new();
    private readonly List<string> _steps = new();

    /// <summary>The messages the loop added to the conversation, without the summaries that shortened it.</summary>
    internal List<ConversationMessage> NewMessages { get; } = [];

    /// <summary>The tools that may have changed something, each once, in the order they ran.</summary>
    public IReadOnlyList<string> ChangedTools => _changedTools;

    /// <summary>Whether any call may have reached outside the workspace (<see cref="ToolChangeRisk.ReachesOutside"/>).</summary>
    public bool ReachedOutside { get; private set; }

    /// <summary>The files the attempt wrote, each once.</summary>
    public IReadOnlyList<string> ChangedFiles => _changedFiles;

    /// <summary>Each tool call (at most <see cref="MaxSteps"/>) with the first line of its result.</summary>
    public IReadOnlyList<string> Steps => _steps;

    /// <summary>Notes a call before it runs.</summary>
    public void Started(string? toolName, string? argumentsJson)
    {
        var name = string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName.Trim();
        if (ToolChangeRisk.MayChange(name, argumentsJson) && !_changedTools.Contains(name, StringComparer.OrdinalIgnoreCase))
            _changedTools.Add(name);
        if (ToolChangeRisk.ReachesOutside(name, argumentsJson)) ReachedOutside = true;
        if (ToolChangeRisk.MayChange(name, argumentsJson) && Read(argumentsJson, "path") is { } path
            && _changedFiles.Count < MaxFiles && !_changedFiles.Contains(path, StringComparer.Ordinal))
            _changedFiles.Add(path);
    }

    /// <summary>Notes a call's result (<paramref name="output"/> already redacted).</summary>
    public void Finished(string? toolName, string? argumentsJson, bool success, string? output)
    {
        if (_steps.Count >= MaxSteps) return;
        var name = string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName.Trim();
        var target = Read(argumentsJson, "path") ?? Read(argumentsJson, "subcommand");
        // Only a change's result line is kept (a write's byte count, a test summary, a commit):
        // a read's output is file content.
        var first = !ToolChangeRisk.MayChange(name, argumentsJson) ? string.Empty : (output ?? string.Empty).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
        if (first.Length > MaxLineChars) first = first[..MaxLineChars] + "…";
        _steps.Add($"{name}{(target is null ? "" : $"({Clip(target)})")}: {(success ? "ok" : "failed")}{(first.Length == 0 ? "" : $" — {first}")}");
    }

    /// <summary>
    /// The record the next provider is given when this attempt is handed over, or null when the
    /// attempt changed nothing. <paramref name="why"/> says why it stopped, in plain words.
    /// </summary>
    public string? Record(string why)
    {
        if (_changedTools.Count == 0) return null;
        var sb = new StringBuilder()
            .Append("## This continues an earlier attempt\n\n")
            .Append("Another provider worked on this task in this workspace and stopped before it finished (")
            .Append(why)
            .Append("). Its changes are still in the workspace. Read them, carry on from where it stopped, and do not redo steps that are done. ")
            .Append("The task above is unchanged.\n");
        if (_changedFiles.Count > 0)
            sb.Append("\nFiles it changed: ").Append(string.Join(", ", _changedFiles.Select(f => $"`{f}`"))).Append('\n');
        if (_steps.Count > 0)
        {
            sb.Append("\nIts tool calls, in order, with the first line of each result:\n");
            foreach (var s in _steps) sb.Append("- ").Append(s).Append('\n');
        }
        return sb.ToString();
    }

    private static string Clip(string s) => s.Length > MaxLineChars ? s[..MaxLineChars] + "…" : s;

    private static string? Read(string? json, string property)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { Length: > 0 } s && !s.Contains('\n')
                ? s.Trim()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
