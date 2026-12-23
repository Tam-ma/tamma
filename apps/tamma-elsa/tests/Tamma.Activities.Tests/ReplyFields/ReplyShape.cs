using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Core.Documents;

namespace Tamma.Activities.Tests.ReplyFields;

/// <summary>
/// One JSON shape a reader accepts. Which fields are required and which values are allowed is found by changing good
/// replies and asking the reader itself, so the exported file cannot say something the code does not do.
/// </summary>
internal sealed record ReplyShape
{
    /// <summary>A value no reader knows.</summary>
    private const string Unknown = "zz-no-such-value";

    public required string Reader { get; init; }
    /// <summary>Type by path: <c>a.b</c> is a field of an object, <c>a[]</c> an item of a list, <c>[]</c> an item of a reply that is a list.</summary>
    public required IReadOnlyDictionary<string, string> Fields { get; init; }
    /// <summary>Replies the reader accepts.</summary>
    public required IReadOnlyList<string> Good { get; init; }
    /// <summary>What the reader complains about; empty when it accepts the reply.</summary>
    public required Func<string, IReadOnlyCollection<string>> Refusals { get; init; }
    /// <summary>The reader's source files: the texts in them are the values to try.</summary>
    public required IReadOnlyList<string> Sources { get; init; }
    /// <summary>What a value that is not listed is read as, for readers that do not refuse it.</summary>
    public IReadOnlyDictionary<string, string> Otherwise { get; init; } = new Dictionary<string, string>();

    /// <summary>Fields that must name something the request gave.</summary>
    public IReadOnlyCollection<string> Ids { get; init; } = [];
    /// <summary>Fields that make the reader refuse the reply whatever they say.</summary>
    public IReadOnlyCollection<string> Refused { get; init; } = [];

    /// <summary>Fields that are required only sometimes. <see cref="NotProbed"/> proves each rule.</summary>
    public IReadOnlyDictionary<string, Rule> Rules { get; init; } = new Dictionary<string, Rule>();

    /// <summary>
    /// The field is required only when the field <paramref name="When"/> has one of the values <paramref name="Is"/> (any
    /// content when there are none), and not when one of the fields <paramref name="OrElse"/> is there instead.
    /// </summary>
    public sealed record Rule(string? When = null, string[]? Is = null, string[]? OrElse = null)
    {
        public string[] OrElse { get; } = OrElse ?? [];

        public bool Applies(string reply) => When is null
            || (Node(reply, When)?.ToString() is { Length: > 0 } value && (Is is null || Is.Contains(value, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>The reader refuses a reply with a field that is not listed; the others ignore it.</summary>
    public bool RefusesOtherFields { get; init; }

    /// <summary>The reader takes a reply without any of its fields.</summary>
    public bool Lenient { get; init; }

    /// <summary>The fields of a typed document, from its record, and its validator as the reader.</summary>
    public static ReplyShape Of(IDocumentType type, string source, params string[] moreGood)
        => new()
        {
            Reader = $"{type.GetType().Name}.Validate",
            Fields = FieldsOf(type.PayloadClrType),
            Good = moreGood.Length > 0 ? moreGood : type.Examples.Where(e => e.IsValid).Select(e => e.PayloadJson).ToList(),
            Refusals = json =>
            {
                using var doc = JsonDocument.Parse(json);
                return type.Validate(doc.RootElement).Violations.Select(v => v.Code).ToHashSet();
            },
            Sources = [$"Tamma.Core/Documents/Types/{source}.cs", "Tamma.Core/Agents/AgentRole.cs", "Tamma.Core/Documents/DocumentTypeKey.cs"],
        };

    public static Dictionary<string, string> FieldsOf(Type type, string prefix = "")
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name is not { } name) continue;
            Add(prefix + name, property.PropertyType);
        }
        return fields;

        void Add(string path, Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t != typeof(string) && typeof(IEnumerable).IsAssignableFrom(t))
            {
                fields[path] = "array";
                Add($"{path}[]", t.IsArray ? t.GetElementType()! : t.GetGenericArguments()[0]);
                return;
            }
            fields[path] = t == typeof(bool) ? "boolean"
                : t == typeof(int) || t == typeof(long) ? "integer"
                : t == typeof(decimal) || t == typeof(double) ? "number"
                : t == typeof(Guid) ? "uuid"
                : t == typeof(string) || t.IsEnum ? "string" : "object";
            if (fields[path] != "object") return;
            foreach (var (name, kind) in FieldsOf(t, $"{path}.")) fields[name] = kind;
        }
    }

    /// <summary>
    /// The fields no good reply has a place for, those that refuse an unknown value while no allowed one was found, and
    /// those whose rule no good reply proves.
    /// </summary>
    public IEnumerable<string> NotProbed() => Fields.Where(f => Good.All(good => Edit(good, f.Key, Unknown) is null)
        || (Refused.Contains(f.Key) && Accepts(f.Key, Unknown))
        || (f.Value == "string" && !Ids.Contains(f.Key) && !Refused.Contains(f.Key) && !Accepts(f.Key, Unknown) && Values(f.Key).Count == 0)).Select(f => f.Key)
        .Concat(Rules.Where(r => !IsProven(r.Key, r.Value)).Select(r => $"{r.Key} (rule)"));

    /// <summary>
    /// The reader refuses a reply without the field where the rule applies, and accepts one without it where it does not,
    /// and with each of the other fields instead.
    /// </summary>
    private bool IsProven(string path, Rule rule)
        => IsRequired(path)
           && (rule.When is null || Good.Any(g => HasParent(g, path) && !rule.Applies(g) && Node(g, path) is null))
           && rule.OrElse.All(other => Good.Any(g => rule.Applies(g) && Node(g, other) is not null && Node(g, path) is null));

    public JsonObject Export()
    {
        var fields = new JsonObject();
        foreach (var (path, type) in Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var field = new JsonObject { ["type"] = type, ["required"] = IsRequired(path) };
            if (Rules.TryGetValue(path, out var rule))
            {
                if (rule.When is { } when)
                    field["when"] = new JsonObject { [when] = new JsonArray((rule.Is ?? ["*"]).Select(v => (JsonNode)v).ToArray()) };
                if (rule.OrElse.Length > 0) field["orElse"] = new JsonArray(rule.OrElse.Select(v => (JsonNode)v).ToArray());
            }
            if (Ids.Contains(path)) field["id"] = true;
            else if (Refused.Contains(path)) field["refused"] = true;
            else if (type == "string" && Values(path) is { Count: > 0 } values)
            {
                if (IsId(path, values))
                {
                    field["id"] = true;
                    fields[path] = field;
                    continue;
                }
                field["values"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray());
                field["ignoresCase"] = values.All(v => Accepts(path, v.ToUpperInvariant()));
            }
            if (Otherwise.TryGetValue(path, out var otherwise)) field["otherwise"] = otherwise;
            fields[path] = field;
        }
        var shape = new JsonObject { ["reader"] = Reader };
        if (RefusesOtherFields) shape["extraFields"] = "refused"; // Where it is not said, the file's own word holds: ignored.
        shape["fields"] = fields;
        return shape;
    }

    /// <summary>Every good reply its rule applies to has it, or one of the fields it may have instead, and is refused without them.</summary>
    private bool IsRequired(string path)
    {
        if (Lenient || path.EndsWith("[]", StringComparison.Ordinal)) return false;
        var rule = Rules.GetValueOrDefault(path) ?? new Rule();
        var replies = Good.Where(g => HasParent(g, path) && rule.Applies(g)).ToList();
        return replies.Count > 0 && replies.All(reply =>
        {
            var without = reply;
            foreach (var field in rule.OrElse.Prepend(path)) without = Edit(without, field, null, onlyIfThere: true) ?? without;
            return without != reply && Refusals(without).Count > 0;
        });
    }

    /// <summary>The object this field belongs to is in the reply.</summary>
    private static bool HasParent(string json, string path)
        => path.LastIndexOf('.') is var dot && (dot < 0 || Node(json, path[..dot]) is JsonObject);

    /// <summary>The reply with one more field in every object.</summary>
    public static string WithExtraFields(string json)
    {
        var root = JsonNode.Parse(json)!;
        Add(root);
        return root.ToJsonString();

        static void Add(JsonNode? node)
        {
            foreach (var child in node is JsonObject o ? o.Select(p => p.Value).ToList() : node is JsonArray a ? a.ToList() : []) Add(child);
            if (node is JsonObject target) target["zz-extra"] = "x";
        }
    }

    /// <summary>The values that do not cause the refusal an unknown one does. None when an unknown one is accepted.</summary>
    private List<string> Values(string path)
    {
        if (Accepts(path, Unknown)) return [];
        // Readers that ignore case accept every spelling: one is enough.
        return Texts.Value.Where(t => Accepts(path, t)).Order(StringComparer.Ordinal)
            .GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The field names something in the same reply, or refers to it: given another name in both places, the reply is
    /// still good. <c>Q-1</c> is refused then, since it counts the questions, so the numbered form counts as an id too.
    /// </summary>
    private bool IsId(string path, List<string> values)
        => values.All(v => Regex.IsMatch(v, "^[A-Z]+-?[0-9]+$")) || Good.Select(g => Text(g, path)).OfType<string>().Any(text =>
            Good.Any(g => g.Contains($"\"{text}\"") && Refusals(g.Replace($"\"{text}\"", $"\"{Unknown}\"")).Count == 0));

    /// <summary>In some good reply, the value does not cause the refusal an unknown one does.</summary>
    private bool Accepts(string path, string value)
    {
        var tried = false;
        foreach (var good in Good)
        {
            if (Edit(good, path, Unknown) is not { } unknown) continue;
            tried = true;
            var refusals = Refusals(unknown);
            if (refusals.Count == 0 || !Refusals(Edit(good, path, value)!).Any(refusals.Contains)) return true;
        }
        return !tried;
    }

    private Lazy<IReadOnlyList<string>> Texts => _texts ??= new(() => Sources
        .SelectMany(s => Regex.Matches(ReplyFieldsFile.Source(s), "\"([A-Za-z][A-Za-z0-9_-]{0,40})\"").Select(m => m.Groups[1].Value))
        .Distinct().ToList());
    private Lazy<IReadOnlyList<string>>? _texts;

    /// <summary>The first text at this path.</summary>
    private static string? Text(string json, string path)
        => Node(json, path) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonNode? Node(string json, string path)
    {
        var at = JsonNode.Parse(json);
        foreach (var step in Regex.Matches(path, @"[^.\[\]]+|\[\]").Select(m => m.Value))
            at = step == "[]" ? (at as JsonArray)?.FirstOrDefault() : (at as JsonObject)?[step];
        return at;
    }

    /// <summary>The reply with the first field at this path set, or removed when the value is null. Null when it has no place for it.</summary>
    private static string? Edit(string json, string path, string? value, bool onlyIfThere = false)
    {
        var root = JsonNode.Parse(json)!;
        JsonNode? at = root;
        var steps = Regex.Matches(path, @"[^.\[\]]+|\[\]").Select(m => m.Value).ToList();
        for (var i = 0; i < steps.Count - 1; i++)
        {
            var next = steps[i] == "[]" ? (at as JsonArray)?.FirstOrDefault() : (at as JsonObject)?[steps[i]];
            if (next is null && !onlyIfThere && steps[i] != "[]" && at is JsonObject parent)
                parent[steps[i]] = next = steps[i + 1] == "[]" ? new JsonArray() : new JsonObject();
            if (next is null) return null;
            at = next;
        }
        if (steps[^1] == "[]")
        {
            if (at is not JsonArray list) return null;
            if (list.Count > 0) list[0] = value; else list.Add(value);
        }
        else
        {
            if (at is not JsonObject target || (onlyIfThere && !target.ContainsKey(steps[^1]))) return null;
            if (value is null) target.Remove(steps[^1]); else target[steps[^1]] = value;
        }
        return root.ToJsonString();
    }
}
