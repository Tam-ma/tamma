using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Tamma.Core.Documents;

/// <summary>
/// Port of tamma-desktop #509: the plan reaches later steps whole (task creation, task review,
/// the pull request) and the test spec reaches its reviewers whole, so both are bounded where
/// they are accepted. The bound is Tamma's prompt budget, not part of the document's contract: a
/// larger document is sent back to its author through the normal repair loop and is never stored.
///
/// <para>The size is the document as later steps get it: compact JSON written with
/// <see cref="DocumentJson.Options"/>, whose encoder writes non-ASCII and HTML-sensitive
/// characters as <c>\uXXXX</c> escapes. That text is what reaches the prompt store (100,000
/// characters per variable), so a document within the bound always reaches it whole.</para>
/// </summary>
public static class DocumentSizeBound
{
    /// <summary>48 KiB (as Desktop's <c>MAX_PROMPT_DOCUMENT_BYTES</c>), in bytes of the JSON
    /// later steps get.</summary>
    public const int MaxPromptDocumentBytes = 48 * 1024;

    private static readonly JsonWriterOptions Compact = new()
    {
        Indented = false,
        // The encoder the stored and forwarded document is written with.
        Encoder = DocumentJson.Options.Encoder,
    };

    /// <summary>The payload's size in bytes of compact JSON, as <see cref="DocumentJson.Options"/>
    /// writes it.</summary>
    public static int CompactBytes(JsonElement payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
            payload.WriteTo(writer);
        return buffer.WrittenCount;
    }

    /// <summary>The violation for a payload over the bound; null when it fits.</summary>
    public static DocumentViolation? Check(JsonElement payload, string code, string what)
    {
        var bytes = CompactBytes(payload);
        if (bytes <= MaxPromptDocumentBytes) return null;
        return new DocumentViolation(code,
            $"The {what} is {bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes of compact JSON (non-ASCII characters count as \\uXXXX escapes); it must be at most "
            + $"48 KiB ({MaxPromptDocumentBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes), because every later step "
            + $"is given the whole {what}. Make it shorter: merge small items and cut repeated text.");
    }
}
