using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Tamma.ElsaServer.BrainCell.Blocks;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>
/// The test data in <c>contract/</c>: made-up flows and messages, with the answers that the form's own checker and example server give for
/// them, so both sides are held to one answer.
/// </summary>
internal static class BlockContract
{
    /// <summary>Beside the tests as they are built, so they also run where nobody has checked out the repository.</summary>
    private static string Folder() => Path.Combine(AppContext.BaseDirectory, "BrainCell", "Blocks", "contract");

    /// <summary>Only for a test that looks into the source, so only where the repository is checked out.</summary>
    public static string Repository
    {
        get
        {
            static string Here([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
            var root = Here();
            while (!Directory.Exists(Path.Combine(root, ".github"))) root = Path.GetDirectoryName(root)!;
            return root;
        }
    }

    public static string Text(string path) => File.ReadAllText(Path.Combine(Folder(), path));
    public static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 1000 });
        return doc.RootElement.Clone();
    }

    public static IEnumerable<string> Lines(string file) => File.ReadLines(Path.Combine(Folder(), file));
    public static IEnumerable<string> Files(string folder) => Directory.EnumerateFiles(Path.Combine(Folder(), folder)).Order(StringComparer.Ordinal);
    public static IEnumerable<Obj> Rows(string file) => Lines(file).Select(l => (Obj)BlockJson.Read(l)!);
    public static IEnumerable<string> Words(object? list) => ((Arr)list!).Cast<string>();

    public static List<string> Codes(object? flow, CancellationToken ct = default) => BlockFlowCheck.Check(flow, ct).Select(p => p.Code).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>Every place of a file, from the outside in, in the order of the file.</summary>
    public static IEnumerable<object[]> Places(object? value, params object[] at)
    {
        if (at.Length > 0) yield return at;
        var inner = value switch
        {
            Obj o => o.Select(x => ((object)x.Key, x.Value)),
            Arr a => a.Select((x, i) => ((object)i, x)),
            _ => [],
        };
        foreach (var (key, x) in inner)
            foreach (var place in Places(x, [.. at, key])) yield return place;
    }

    public static object? Get(object? value, IEnumerable<object> at) => at.Aggregate(value, (v, k) => k is string name ? ((Obj)v!)[name] : ((Arr)v!)[(int)k]);

    /// <summary>A copy with another value at this place. Only the way down is copied.</summary>
    public static object? Put(object? into, ReadOnlySpan<object> at, object? value, bool gone = false)
    {
        if (at.Length == 0) return value;
        if (at[0] is string name)
        {
            var o = new Obj((Obj)into!, StringComparer.Ordinal);
            // As in Python: a new value keeps the place of the old one.
            if (at.Length == 1 && gone) o = o.Where(x => x.Key != name).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            else o[name] = Put(o.GetValueOrDefault(name), at[1..], value, gone);
            return o;
        }
        var a = new Arr((Arr)into!);
        if (at.Length == 1 && gone) a.RemoveAt((int)at[0]);
        else a[(int)at[0]] = Put(a[(int)at[0]], at[1..], value, gone);
        return a;
    }

    public static object[] Place(object? written) => ((Arr)written!).Select(k => k is BigInteger n ? (int)n : k!).ToArray();

    /// <summary>What a value is replaced with, in the order of the answers in <c>damaged.jsonl</c>.</summary>
    public static readonly object?[] Values = ((Arr)BlockJson.Read("""[null, true, 7, -1, 1.5, "", "two words", [], [[]], [{}], ["a", "a"], [null], {}, {"x": null}, {"": 1}]""")!).ToArray();
}
