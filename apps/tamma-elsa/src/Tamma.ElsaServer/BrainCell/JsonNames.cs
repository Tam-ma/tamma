using System.Text;
using System.Text.Json;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The one check for a name that an object has twice. The serializer keeps the last value and says
/// nothing, so <c>{"met": -1, "met": 1}</c> would hide the first one from every later check.
/// </summary>
public static class JsonNames
{
    /// <summary>Throws a <see cref="JsonException"/> when any object, at any depth, has a name more than once, or when the JSON is malformed.</summary>
    public static void RequireUnique(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        var open = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    open.Push(new HashSet<string>(StringComparer.Ordinal));
                    break;
                case JsonTokenType.EndObject:
                    open.Pop();
                    break;
                // GetString resolves escapes, so "m\u0065t" is "met". The name itself is not repeated: it may be free text.
                case JsonTokenType.PropertyName when !open.Peek().Add(Name(ref reader)):
                    throw new JsonException("an object has a name more than once");
            }
        }
    }

    public static void RequireUnique(string json) => RequireUnique(Encoding.UTF8.GetBytes(json));

    private static string Name(ref Utf8JsonReader reader)
    {
        try { return reader.GetString()!; }
        catch (InvalidOperationException) { throw new JsonException("a name is not valid text"); }
    }
}
