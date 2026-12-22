using System.Globalization;
using System.Text.RegularExpressions;
using Tamma.Api.Services.Agents;
using Tamma.FlowStore;

namespace Tamma.Api.Services.PromptStore.Published;

/// <summary>
/// One prompt of the flow store, by its name there: <c>role/action</c>, or <c>role/_system</c> for the role's system
/// text. The body is the whole file after the front matter, the "Standalone input and reply" part included: an API
/// caller has no flow step that says what goes in and out.
/// </summary>
public sealed partial record PublishedPrompt(
    string Name, string Sha256, string Body, int Version, IReadOnlyList<string> Variables, bool EnableTools, int MaxTokens)
{
    public const string SystemName = "_system";

    /// <summary>The variables a caller must fill (front matter <c>required</c>, a part of <c>variables</c>). The others may be left out.</summary>
    public IReadOnlyList<string> Required { get; init; } = Array.Empty<string>();

    [GeneratedRegex(@"\A[a-z]+(?:_[a-z]+)*/(?:_system|[a-z]+(?:-[a-z]+)*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameShape();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex VariableShape();

    public static bool IsName(string name) => NameShape().IsMatch(name);

    /// <summary>Null when the bytes are not a prompt file.</summary>
    public static PublishedPrompt? Read(string name, string sha256, byte[] bytes)
    {
        string text;
        try { text = StoreText.DecodeUtf8(bytes); }
        catch (ArgumentException) { return null; }
        if (PromptFileParts.Split(text) is not { } parts || string.IsNullOrWhiteSpace(parts.Body)) return null;

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in parts.FrontMatter.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !keys.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim())) return null;
        }
        var version = 0;
        var maxTokens = DefaultAgentConfig.DefaultMaxTokens;
        var enableTools = false;
        var variables = Array.Empty<string>();
        var required = Array.Empty<string>();
        foreach (var (key, value) in keys)
        {
            var valid = key switch
            {
                "version" => IsCount(value, out version),
                "maxTokens" => IsCount(value, out maxTokens),
                "enableTools" => (enableTools = value == "true") || value == "false",
                "variables" => (variables = Names(value)).All(v => VariableShape().IsMatch(v)),
                "required" => (required = Names(value)).Length > 0,
                _ => false,
            };
            if (!valid) return null;
        }
        if (version == 0 || required.Except(variables, StringComparer.Ordinal).Any()) return null;
        return new PublishedPrompt(name, sha256, parts.Body, version, variables, enableTools, maxTokens) { Required = required };
    }

    private static string[] Names(string value) => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool IsCount(string value, out int count)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count > 0;
}

/// <summary>The prompts of one signed index. It never changes: a refresh makes a new one.</summary>
public sealed class PublishedPromptSet(long seq, string payloadSha256, IEnumerable<PublishedPrompt> prompts, IEnumerable<string> unavailable)
{
    private readonly Dictionary<string, PublishedPrompt> _prompts = prompts.ToDictionary(p => p.Name, StringComparer.Ordinal);

    /// <summary>The name its kept copy has.</summary>
    public string Store { get; init; } = string.Empty;
    public long Seq { get; } = seq;
    public string PayloadSha256 { get; } = payloadSha256;
    public IReadOnlyCollection<PublishedPrompt> Prompts => _prompts.Values;
    /// <summary>The names the index lists whose file is missing or bad, in order.</summary>
    public IReadOnlyList<string> Unavailable { get; } = unavailable.Order(StringComparer.Ordinal).ToList();

    public PublishedPrompt? Find(string name) => _prompts.GetValueOrDefault(name);
    public PublishedPrompt? Find(string role, string action) => Find($"{role}/{action}");
    public PublishedPrompt? FindSystem(string role) => Find(role, PublishedPrompt.SystemName);

    /// <summary>The hash of each role's system prompt, by role.</summary>
    public IReadOnlyDictionary<string, string> SystemPrompts()
        => Prompts.Where(p => p.Name.EndsWith($"/{PublishedPrompt.SystemName}", StringComparison.Ordinal))
            .ToDictionary(p => p.Name[..p.Name.IndexOf('/')], p => p.Sha256, StringComparer.Ordinal);

    /// <summary>The index has this prompt, also when its file is missing or bad.</summary>
    public bool Lists(string role, string action) => $"{role}/{action}" is var name && (_prompts.ContainsKey(name) || Unavailable.Contains(name));
}

/// <summary>The prompts in use now. A caller that needs more than one takes <see cref="Active"/> once.</summary>
public sealed class PublishedPromptState
{
    private volatile PublishedPromptSet? _active;
    private volatile string? _lastFailure;

    /// <summary>Null until a set was read from the store or its kept copy.</summary>
    public PublishedPromptSet? Active { get => _active; internal set => _active = value; }
    /// <summary>
    /// A role may do an action when the store lists a prompt for the two. Before a set was read, the typed table
    /// of <see cref="RolePhaseMap"/> answers, so that a tenant's overrides keep working.
    /// </summary>
    public bool MayDo(string role, string action)
        => action != PublishedPrompt.SystemName && (Active?.Lists(role, action) ?? RolePhaseMap.IsRoleEligibleForPhase(action, role));

    /// <summary>Why the last check of the store failed (a <c>BrainFlowReasons</c> value), or null.</summary>
    public string? LastFailure { get => _lastFailure; internal set => _lastFailure = value; }
}
