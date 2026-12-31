using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// Reads JSON strictly into plain values: <c>Dictionary</c>, <c>List</c>, <c>string</c>, <c>bool</c>, <see cref="BigInteger"/> for a whole
/// number, <c>double</c> for any other, and null. A name twice in one object and a file above the limits are refused. A number without end and
/// half a character are read: the check says what is wrong with them (see <see cref="Odd"/>), and what is stored never stops a program.
/// </summary>
internal static partial class BlockJson
{
    public const int MostBytes = 2_000_000;
    private const int Deepest = 900;
    private const int MostDigits = 4300;
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <exception cref="JsonException">It is no flow file. The message never quotes it.</exception>
    public static object? Read(ReadOnlySpan<byte> json, int most = MostBytes)
    {
        if (json.Length > most) throw new JsonException("too big");
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = Deepest });
            reader.Read();
            var value = Value(ref reader);
            return reader.Read() ? throw new JsonException("more than one value") : value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DecoderFallbackException)
        {
            throw new JsonException("a text that is none");
        }
        catch (JsonException ex) when (ex.InnerException is not null || ex.Path is not null || ex.LineNumber is not null)
        {
            throw new JsonException("no JSON");
        }
    }

    /// <summary>The same for a text that .NET wrote.</summary>
    public static object? Read(string json) => Read(Encoding.UTF8.GetBytes(json), BytesIn(json) > MostBytes ? 0 : int.MaxValue);

    /// <summary>.NET always writes a character above U+FFFF as two escapes. In the file it has four bytes and not twelve.</summary>
    private static long BytesIn(string json) => Encoding.UTF8.GetByteCount(json) - 8L * EscapedPair().Matches(json).Count;

    [GeneratedRegex(@"\\u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2}", RegexOptions.CultureInvariant)] private static partial Regex EscapedPair();

    private static object? Value(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var o = new Dictionary<string, object?>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = Text(ref reader);
                    reader.Read();
                    if (!o.TryAdd(name, Value(ref reader))) throw new JsonException("a name twice in one object");
                }
                return o;
            case JsonTokenType.StartArray:
                var a = new List<object?>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) a.Add(Value(ref reader));
                return a;
            case JsonTokenType.String: return Text(ref reader);
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            case JsonTokenType.Number: return Number(Encoding.ASCII.GetString(reader.ValueSpan));
            default: return null;
        }
    }

    private static string Text(ref Utf8JsonReader reader)
    {
        try { return reader.GetString()!; }
        // Half a character, or bytes that are no text at all.
        catch (InvalidOperationException) { return Unescaped(Strict.GetString(reader.ValueSpan)); }
    }

    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>The reader has seen already that every escape is well written.</summary>
    private static string Unescaped(string raw)
    {
        var text = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { text.Append(raw[i]); continue; }
            var next = raw[++i];
            if (next == 'u') { text.Append((char)ushort.Parse(raw.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)); i += 4; }
            else text.Append(next switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => next });
        }
        return text.ToString();
    }

    /// <summary><c>1.0</c> and <c>1e2</c> are not whole numbers. One that no program writes is without end, and has no writing.</summary>
    public static object Number(string raw)
        => raw.AsSpan().ContainsAny('.', 'e', 'E') ? double.Parse(raw, CultureInfo.InvariantCulture)
            : raw.Length > MostDigits ? raw[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity : BigInteger.Parse(raw, CultureInfo.InvariantCulture);

    /// <summary>What the first value is that not every database and program keeps as it is: a number over 32 bit, or a text with a zero byte or half a character. Null if there is none.</summary>
    public static string? Odd(object? value)
    {
        var todo = new Stack<object?>([value]);
        while (todo.TryPop(out var x))
            switch (x)
            {
                case Dictionary<string, object?> o: foreach (var (name, y) in o) { todo.Push(name); todo.Push(y); } break;
                case List<object?> a: foreach (var y in a) todo.Push(y); break;
                case string s when !CanBeStored(s): return "a text";
                case BigInteger n when n < int.MinValue || n > int.MaxValue: return "a number";
                case double d when !(d >= int.MinValue && d < 2147483648.0): return "a number";
            }
        return null;
    }

    /// <summary>Whether a database keeps this text: not with a zero byte or half a character.</summary>
    public static bool CanBeStored(string s) => !s.Contains('\0') && !HasHalf(s);

    private static bool HasHalf(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        return false;
    }

    /// <summary>Half a character is written as itself, so two texts never have the same writing.</summary>
    private static string Quoted(string s)
        => !HasHalf(s) ? JsonSerializer.Serialize(s, Plain) : $"\"{string.Concat(s.Select(c => char.IsSurrogate(c) ? $"\\u{(int)c:x4}" : JsonSerializer.Serialize(c.ToString(), Plain)[1..^1]))}\"";

    /// <summary>One spelling for the same value, whatever the order of the fields. <c>1</c>, <c>1.0</c> and <c>true</c> are three values.</summary>
    public static string Said(object? value)
    {
        var said = new StringBuilder();
        Say(value, said);
        return said.ToString();
    }

    private static void Say(object? value, StringBuilder said)
    {
        switch (value)
        {
            case null: said.Append("null"); break;
            case bool b: said.Append(b ? "true" : "false"); break;
            case BigInteger n: said.Append(n.ToString(CultureInfo.InvariantCulture)); break;
            case double d when !double.IsFinite(d): throw new InvalidOperationException("a number without end");
            case double d: said.Append(d.ToString("R", CultureInfo.InvariantCulture)).Append('f'); break;
            case string s: said.Append(Quoted(s)); break;
            case List<object?> list:
                said.Append('[');
                for (var i = 0; i < list.Count; i++) { if (i > 0) said.Append(','); Say(list[i], said); }
                said.Append(']');
                break;
            case Dictionary<string, object?> o:
                said.Append('{');
                var first = true;
                foreach (var name in o.Keys.Order(StringComparer.Ordinal))
                {
                    if (!first) said.Append(',');
                    first = false;
                    said.Append(Quoted(name)).Append(':');
                    Say(o[name], said);
                }
                said.Append('}');
                break;
            default: throw new InvalidOperationException("not a value of a flow file");
        }
    }
}

/// <summary>The names and values the form knows, and how a declared value is looked at.</summary>
internal static partial class BlockWords
{
    public const string Form = "blocks.v1";
    public const string Version = "4.0";
    public const string Stopped = "stopped";
    public const string NotAllowed = "not_allowed";
    /// <summary>So many ways inside one another, and so many parts.</summary>
    public const int Deepest = 40;
    /// <summary>So many places the map of a flow may have.</summary>
    public const int MostPlaces = 3000;

    public static bool IsName(object? v) => v is string s && Name().IsMatch(s);
    public static bool IsKey(object? v) => v is string s && Key().IsMatch(s);
    public static bool IsCounter(object? v) => v is string s && Counter().IsMatch(s);
    public static bool IsFlow(object? v) => v is string s && Flow().IsMatch(s);
    public static bool IsId(object? v) => v is string s && Id().IsMatch(s);

    /// <summary>Only blanks counts as no text.</summary>
    public static bool IsText(object? v) => v is string s && !s.All(c => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f');

    /// <summary>Whether a value is one that this field allows. Null is only "no id yet".</summary>
    public static bool Fits(Dictionary<string, object?> field, object? v) => field["type"] switch
    {
        "bool" => v is bool,
        "number" => v is BigInteger n && n >= (BigInteger)field["min"]! && n <= (BigInteger)field["max"]!,
        "word" => v is string && ((List<object?>)field["values"]!).Contains(v),
        _ => v is null || IsId(v),
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)] private static partial Regex Name();
    [GeneratedRegex(@"\A(?=.{1,64}\z)[a-z][a-z0-9_]*(\.[a-z0-9_]+)*\z", RegexOptions.CultureInvariant)] private static partial Regex Key();
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}(\.[a-z][a-z0-9_]{0,63})?\z", RegexOptions.CultureInvariant)] private static partial Regex Counter();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,99}\z", RegexOptions.CultureInvariant)] private static partial Regex Flow();
    [GeneratedRegex(@"\A[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant)] private static partial Regex Id();
}

/// <summary>
/// The app's own list of what a flow may name: tools, kinds of work, action keys and so on. The app decides what each of them does; the
/// check only looks whether a name is there and which marks it has.
/// </summary>
internal sealed class BlockAppList
{
    private const string Resource = "blocks-app-list.json";
    private static readonly Lazy<BlockAppList> s_built = new(() =>
    {
        using var stream = typeof(BlockAppList).Assembly.GetManifestResourceStream(Resource) ?? throw new InvalidOperationException($"{Resource} is not in the assembly.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return new BlockAppList((Dictionary<string, object?>)BlockJson.Read(bytes.ToArray())!);
    });

    private readonly Dictionary<string, object?> _list;
    private BlockAppList(Dictionary<string, object?> list) => _list = list;

    public static BlockAppList Built => s_built.Value;

    public Dictionary<string, object?> Of(string name) => (Dictionary<string, object?>)_list[name]!;
    public bool Has(string list, object? name) => name is string s && Of(list).ContainsKey(s);
    /// <summary>A mark of one entry; an entry that isn't there has none.</summary>
    public bool Marks(string list, object? name, string mark) => Has(list, name) && Of(list)[(string)name!] is Dictionary<string, object?> e && e.TryGetValue(mark, out var v) && v is true;
    /// <summary>The names that one entry has under a field; none if there is no such entry.</summary>
    public IReadOnlyList<object?> Names(string list, object? name, string field)
        => Has(list, name) && Of(list)[(string)name!] is Dictionary<string, object?> e && e.TryGetValue(field, out var v) && v is List<object?> names ? names : [];
}
