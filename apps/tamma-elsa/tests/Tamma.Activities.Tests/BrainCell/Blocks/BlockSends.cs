using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>The messages of one person about the sample flow, on whatever keeps the tables.</summary>
internal static class BlockSends
{
    public const string Flow = "sample-flow";
    public const string First = "2.0.0";
    public const string Computer = "7d1e4c90-52ab-4f6e-8a37-0c9b1f2d3e44";
    public static readonly BlockAsker Me = new("me", true);
    public static string Sample => BlockContract.Text("sample-flow.json");
    /// <summary>What is reported about the sample until it is completed.</summary>
    public static readonly (string Block, string Result, string State)[] Way = [("look", "ready", """{"tracker":"there"}"""), ("file_issue", "filed", """{"filed":true,"file_tries":1}"""), ("link", "done", "{}")];

    /// <summary>The sample with so many more fields and inputs, each with the longest name there is.</summary>
    public static string Wide(int fields, int inputs, string flow = Flow)
    {
        var json = JsonNode.Parse(Sample)!;
        json["workflow_id"] = flow;
        var (look, link) = (json["stages"]![0]!, json["stages"]![2]!);
        var reads = link["inside"]!["stages"]![0]!["reads_state"]!.AsArray();
        for (var n = 0; n < fields; n++)
        {
            look["state"]![Long("f", n)] = new JsonObject { ["type"] = "number", ["min"] = 0, ["max"] = 9, ["default"] = 0, ["used_by"] = new JsonArray("link"), ["why"] = "x" };
            foreach (var (_, way) in look["inside"]!["stages"]![0]!["routes"]!.AsObject()) way!["set"]![Long("f", n)] = 1;
            reads.Add(Long("f", n));
        }
        for (var n = 0; n < inputs; n++)
        {
            json["inputs"]![Long("i", n)] = new JsonObject { ["type"] = "bool", ["used_by"] = new JsonArray("link"), ["why"] = "x" };
            reads.Add(Long("i", n));
        }
        return json.ToJsonString();
    }

    /// <summary>So many versions, of the sample and of a second flow in turn: 1.0.0, 1.0.1 and so on. Every third is withdrawn.</summary>
    public static BlockContents Many(int versions)
    {
        var (sample, second) = (Sample, BlockContract.Text("other-flow.json"));
        var all = Enumerable.Range(0, versions).Select(n => (Key: new BlockKey(n % 2 == 0 ? Flow : "other-flow", $"1.0.{n}"), Json: n % 2 == 0 ? sample : second, Off: n % 3 == 0)).ToList();
        return new()
        {
            Flows = all.ToImmutableDictionary(v => v.Key, v => v.Json),
            Marks = all.ToImmutableDictionary(v => v.Key, v => new BlockMarkRow(v.Key.Flow, v.Key.Version, BlockDefinition.Read(v.Json).Hash!, v.Off)),
            Withdrawn = all.Where(v => v.Off).Select(v => v.Key).ToImmutableHashSet(),
        };
    }

    public static string Long(string kind, int n) => $"{kind}{n}_".PadRight(64, 'x');
    public static JsonObject WideInputs(int inputs) => new([new("mode", "file_and_link"), .. Enumerable.Range(0, inputs).Select(n => KeyValuePair.Create(Long("i", n), (JsonNode?)(n % 2 == 0)))]);
    public static JsonObject WideState(int fields) => new([new("tracker", "there"), .. Enumerable.Range(0, fields).Select(n => KeyValuePair.Create(Long("f", n), (JsonNode?)(n % 10)))]);

    public static string NewId() => Guid.NewGuid().ToString();
    public static Obj Object(string json) => BlockStored.ObjectIn(json)!;

    private static async Task<BrainCellResult<BlockRunResponse>> SendAsync(IBlockTables tables, BlockReads reads, Func<BlockStore, BlockReply> message)
        => (await tables.WorkAsync(reads, t => message(t) is var r ? (r, r.Change) : default, default)).Answer;

    public static Task<string?> PublishAsync(this IBlockTables tables, string json, string version = First, string flow = Flow)
        => tables.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Publish(t, flow, version, json), default);

    public static Task<string?> WithdrawAsync(this IBlockTables tables, string version = First, string flow = Flow)
        => tables.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Withdraw(t, flow, version), default);

    public static Task<BrainCellResult<BlockRunResponse>> StartAsync(this IBlockTables tables, string run, BlockAsker? who = null, string flow = Flow, Obj? inputs = null)
    {
        var m = new BlockStartRequest { Caller = BrainCellCatalogFlowTests.Caller(CellPool.Desktop), RunId = run, Computer = Computer, MayBegin = true, Flow = flow, Inputs = inputs ?? Object("""{"mode":"file_and_link"}""") };
        return SendAsync(tables, BlockReads.Start(m), t => BlockServer.Start(t, who ?? Me, m, null, 1));
    }

    public static Task<BrainCellResult<BlockRunResponse>> ReportAsync(this IBlockTables tables, string run, BlockReport m, BlockAsker? who = null)
        => SendAsync(tables, BlockReads.Report(run, m), t => BlockServer.Report(t, who ?? Me, run, m, 1));

    /// <summary>The sample's report with this number.</summary>
    public static BlockReport Report(int number, string version = First) => new(Computer, Flow, version, Way[number - 1].Block, number, Way[number - 1].Result, Object(Way[number - 1].State));

    public static Task<BrainCellResult<BlockRunResponse>> WhereAsync(this IBlockTables tables, string run, BlockAsker? who = null)
        => SendAsync(tables, BlockReads.Run(run), t => BlockServer.Where(t, who ?? Me, run, 1));

    public static Task<BrainCellResult<BlockRunResponse>> EndAsync(this IBlockTables tables, string run, BlockAsker? who = null)
        => SendAsync(tables, BlockReads.Run(run), t => BlockServer.End(t, who ?? Me, run));

    public static Task<IReadOnlyList<string>> EraseAsync(this IBlockTables tables, string person)
        => tables.WorkAsync(new BlockReads([], Person: person, Alone: BlockAlone.Ends), t => BlockServer.Erase(t, person) is var (change, left) ? (left, change) : default, default);

    /// <summary>A run after so many reports.</summary>
    public static async Task RunAsync(this IBlockTables tables, string run, int reports, BlockAsker? who = null)
    {
        Good(await tables.StartAsync(run, who));
        for (var n = 1; n <= reports; n++) Good(await tables.ReportAsync(run, Report(n), who));
    }

    public static BlockRunResponse Good(BrainCellResult<BlockRunResponse> answer) => answer.Value ?? throw new InvalidOperationException($"{answer.StatusCode} {answer.Error}");
}
