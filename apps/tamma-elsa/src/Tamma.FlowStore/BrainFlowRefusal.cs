namespace Tamma.FlowStore;

/// <summary>
/// Why the cell refused what the store holds, or has no version of a flow to start: the
/// <c>reason</c> in logs, in <c>GET /manifest</c> and in a <c>503 flow_unavailable</c>.
/// </summary>
public static class BrainFlowReasons
{
    // The store could not be read.
    public const string Unreachable = "store_unreachable";
    public const string AccessDenied = "store_access_denied";
    public const string NoIndex = "store_empty";

    public const string NotConfigured = "store_not_configured";

    // The index was refused.
    public const string BadIndex = "index_malformed";
    public const string BadSignature = "bad_signature";
    public const string WrongStore = "wrong_store";
    public const string IndexWentBack = "index_went_back";
    public const string IndexChanged = "index_changed_without_new_number";

    // A file the index names was refused.
    public const string MissingDefinition = "definition_missing";
    public const string WrongHash = "wrong_hash";
    /// <summary>The version was published before with another flow in it. A version never changes.</summary>
    public const string VersionTaken = "version_taken";
    /// <summary>As many versions in the form <c>blocks.v1</c> are stored as there may be.</summary>
    public const string TooManyVersions = "too_many_versions";

    // The cell's own problem (its database, or an unexpected error).
    public const string CellError = "cell_error";

    // A start was refused although the index is good.
    public const string NotChecked = "store_not_checked_yet";
    public const string NotInStore = "not_in_store";
    public const string NoValidVersion = "no_valid_version";
}

/// <summary>The store's content is refused as a whole; the cell keeps its last good set. Carries no content and no secret.</summary>
public sealed class BrainFlowRefusedException(string reason, string? what = null)
    : Exception(what is null ? reason : $"{reason} ({what})")
{
    public string Reason { get; } = reason;
    /// <summary>A flow version, status or error type; never content.</summary>
    public string? What { get; } = what;
}
