using System.Text.Json;

namespace Tamma.Core.Text;

/// <summary>Checks on a model's JSON reply before its fields are trusted.</summary>
public static class ReplyJson
{
    /// <summary>
    /// True when the object names a field twice. The parser then keeps one of the values without a word,
    /// so a reply that says two things would be read as one of them.
    /// </summary>
    public static bool RepeatsAField(JsonElement obj)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return obj.EnumerateObject().Any(field => !seen.Add(field.Name));
    }
}
