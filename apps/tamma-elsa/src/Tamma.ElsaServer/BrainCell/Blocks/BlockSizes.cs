using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// How big a message about a flow can get at most, worked out from what the flow declares: every value the longest it can be, every id and
/// number as long as there are any. The form has no such limit; it is looked at when a version is published.
/// </summary>
internal static class BlockSizes
{
    /// <summary>Bytes of a <c>start</c> or a <c>report</c> as the app sends it, written plainly.</summary>
    public const int MostMessage = 32_768;
    /// <summary>Bytes of an answer with a block, as the cell writes it.</summary>
    public const int MostAnswer = 786_432;

    private const string LongestId = "00000000-0000-4000-8000-000000000000";
    private const string LongestVersion = "999999999.999999999.999999999";

    public static long StartOf(BlockFlow flow)
        => Members(("run_id", Text(LongestId)), ("computer", Text(LongestId)), ("flow", Text(flow.Id ?? "")), ("inputs", Values(flow.Inputs)));

    /// <summary>The biggest report of this block. <c>stopped</c> has no values.</summary>
    public static long ReportOf(BlockFlow flow, string block)
        => flow.ResultsOf(block).Max(result => Members(
            ("run_id", Text(LongestId)), ("computer", Text(LongestId)), ("flow", Text(flow.Id ?? "")), ("version", Text(LongestVersion)), ("block", Text(block)),
            ("number", Digits(int.MaxValue)), ("result", Text(result)), ("state", result == BlockWords.Stopped ? Members() : Values(flow.StateOf(block)))));

    /// <summary>The biggest answer with this block: every field of the flow has its longest value, and every counter of the block is used up.</summary>
    public static long AnswerOf(BlockFlow flow, string block)
    {
        var answer = new BlockRunResponse { RunId = LongestId, Flow = flow.Id ?? "", Version = LongestVersion, Number = int.MaxValue, State = ImmutableSortedDictionary<string, BlockValue>.Empty };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(BlockServer.With(answer, flow, block, flow.CountersOf(block)), BrainCellWire.Options).LongLength;
        return bytes - Members() + Values(flow.BlockIds.SelectMany(b => flow.StateOf(b)));
    }

    /// <summary>What is too big, in plain sentences; of the reports and of the answers only the biggest is named.</summary>
    public static IEnumerable<string> TooBig(BlockFlow flow)
    {
        if (StartOf(flow) is var start && start > MostMessage) yield return $"the biggest start of the flow {flow.Id} has {start} bytes, and at most {MostMessage} are allowed";
        var (block, bytes) = Biggest(flow, ReportOf);
        if (bytes > MostMessage) yield return $"the biggest report of the flow {flow.Id}, block {block}, has {bytes} bytes, and at most {MostMessage} are allowed";
        (block, bytes) = Biggest(flow, AnswerOf);
        if (bytes > MostAnswer) yield return $"the biggest answer of the flow {flow.Id} with the block {block} has {bytes} bytes, and at most {MostAnswer} are allowed";
    }

    public static (string Block, long Bytes) Biggest(BlockFlow flow, Func<BlockFlow, string, long> of) => flow.BlockIds.Select(b => (b, of(flow, b))).MaxBy(x => x.Item2);

    private static long Members(params (string Name, long Bytes)[] members) => 2 + members.Sum(m => Text(m.Name) + 1 + m.Bytes) + Math.Max(0, members.Length - 1);
    private static long Values(IEnumerable<KeyValuePair<string, object?>> fields) => Members(fields.Select(f => (f.Key, Longest((Obj)f.Value!))).ToArray());

    private static long Longest(Obj field) => field["type"] switch
    {
        "bool" => "false".Length,
        "number" => Digits(field["max"]!),
        "word" => ((List<object?>)field["values"]!).Max(w => Text((string)w!)),
        _ => Text(LongestId),
    };

    private static long Digits(object number) => Convert.ToString(number, CultureInfo.InvariantCulture)!.Length;
    private static long Text(string text) => Encoding.UTF8.GetByteCount(text) + 2;
}
