namespace Tamma.Data.Entities;

/// <summary>
/// The last verified index of the prompt store, one row per store. With <see cref="KeptPrompt"/> it lets the API start
/// while the store cannot be reached. Control-plane resident, FK-free, and excluded from the startup DROP list.
/// </summary>
public class KeptPromptSetRow
{
    /// <summary>The store's channel, with a prefix for a test build's own.</summary>
    public string Store { get; set; } = null!;
    /// <summary>The index's number. It never goes down.</summary>
    public long Seq { get; set; }
    public string PayloadSha256 { get; set; } = null!;
    /// <summary>The signed index as read.</summary>
    public string Envelope { get; set; } = null!;
}

/// <summary>A role's system prompt the store published at some time, so that a hash is never taken for another role's or another kind of file.</summary>
public class KeptSystemPrompt
{
    public string Store { get; set; } = null!;
    public string Role { get; set; } = null!;
    public string Sha256 { get; set; } = null!;
}

/// <summary>One prompt file, byte for byte, by its hash.</summary>
public class KeptPrompt
{
    public string Sha256 { get; set; } = null!;
    public byte[] Content { get; set; } = null!;
}
