using System.Text.RegularExpressions;

namespace Tamma.FlowStore;

/// <summary>One prompt the index lists, under <c>&lt;role&gt;/&lt;action&gt;</c> or <c>&lt;role&gt;/_system</c>.</summary>
public sealed partial record BrainPromptIndexEntry(string Path, string Sha256, int Size)
{
    /// <summary>The largest a prompt file may be.</summary>
    public const int MaxTextBytes = 64 * 1024;

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Hex();

    /// <summary>The one path the text of <paramref name="name"/> with this hash can have.</summary>
    public static string PathOf(string name, string sha256) => $"prompts/{name}/{sha256}.md";

    /// <summary>The entry is one for <paramref name="name"/>, of an allowed size. Nothing is read for any other.</summary>
    public bool IsFor(string name) => Size is >= 1 and <= MaxTextBytes && Sha256Hex().IsMatch(Sha256) && Path == PathOf(name, Sha256);

    /// <summary>The bytes are exactly the ones the signed index lists.</summary>
    public bool Lists(byte[] bytes) => bytes.Length == Size && StoreText.Sha256Of(bytes) == Sha256;

    /// <summary>The file's bytes, not checked yet; null when there is none, or it is larger than listed (a bad prompt, not a bad store).</summary>
    public async Task<byte[]?> ReadAsync(IBrainFlowObjectStore store, string channel, CancellationToken ct)
    {
        try { return await store.GetAsync($"{channel}/{Path}", Size, ct).ConfigureAwait(false); }
        catch (BrainFlowRefusedException ex) when (ex.Reason == BrainFlowReasons.WrongHash) { return null; }
    }
}

/// <summary>The two parts of a prompt file: <c>key: value</c> lines between two <c>---</c> lines, then the text.</summary>
public sealed record PromptFileParts(string FrontMatter, string Body)
{
    private const string Delimiter = "---\n";

    /// <summary>Null when the file has no complete front matter. Line endings become <c>\n</c>.</summary>
    public static PromptFileParts? Split(string file)
    {
        file = file.Replace("\r\n", "\n");
        if (!file.StartsWith(Delimiter, StringComparison.Ordinal)) return null;
        var end = file.IndexOf("\n" + Delimiter, Delimiter.Length - 1, StringComparison.Ordinal);
        if (end < 0) return null;
        return new PromptFileParts(end < Delimiter.Length ? string.Empty : file[Delimiter.Length..end], file[(end + 1 + Delimiter.Length)..]);
    }
}
