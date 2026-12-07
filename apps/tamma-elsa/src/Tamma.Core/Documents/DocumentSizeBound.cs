using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tamma.Core.Documents;

/// <summary>
/// Port of tamma-desktop #509: the plan and the test spec reach every later step whole (the task
/// splitter, the task reviewers, final acceptance), so they are bounded where they are accepted.
/// The bound is Tamma's prompt budget, not part of the document's contract: a larger document is
/// sent back to its author through the normal repair loop and is never stored.
/// </summary>
public static class DocumentSizeBound
{
    /// <summary>48 KiB, measured in UTF-8 bytes of compact JSON (as Desktop's
    /// <c>MAX_PROMPT_DOCUMENT_BYTES</c>).</summary>
    public const int MaxPromptDocumentBytes = 48 * 1024;

    private static readonly JsonWriterOptions Compact = new()
    {
        Indented = false,
        // Non-ASCII text is counted as its UTF-8 bytes, not as \uXXXX escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The payload's size in UTF-8 bytes of compact JSON.</summary>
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
            $"The {what} is {bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes of compact JSON; it must be at most "
            + $"48 KiB ({MaxPromptDocumentBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes), because every later step "
            + $"is given the whole {what}. Make it shorter: merge small items and cut repeated text.");
    }
}
