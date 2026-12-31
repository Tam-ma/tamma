using Microsoft.Extensions.Logging.Abstractions;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// The way for whoever runs the server to look at the tables for runs in the form <c>blocks.v1</c> and to put right what no message may:
/// <c>blocks check</c>, <c>blocks write-mark &lt;flow&gt; &lt;version&gt; &lt;flow file&gt;</c> and <c>blocks write-note &lt;run id&gt;</c>.
/// It says ids, versions and codes only. See <c>docs/brain-cell/runs-in-blocks.md</c>.
/// </summary>
internal static class BlockRepair
{
    private const string Usage = "blocks check | blocks write-mark <flow> <version> <flow file> | blocks write-note <run id>";

    /// <returns>0: fine; 1: something is wrong or was refused; 2: the tables can't be used, or the command isn't known.</returns>
    public static async Task<int> RunAsync(string[] asked, string connectionString, TextWriter say, CancellationToken ct)
    {
        var tables = new PostgresBlockTables(connectionString, NullLogger.Instance);
        await tables.LookOnlyAsync(ct).ConfigureAwait(false);
        return await RunAsync(asked, tables, say, ct).ConfigureAwait(false);
    }

    internal static async Task<int> RunAsync(string[] asked, IBlockTables tables, TextWriter say, CancellationToken ct)
    {
        if (tables.State != BlockTablesState.Ready)
        {
            await say.WriteLineAsync($"tables: {tables.State.ToString().ToLowerInvariant()}").ConfigureAwait(false);
            return 2;
        }
        switch (asked)
        {
            case ["check"]:
                var ((runs, versions), open) = await tables.LookAsync(BlockReads.All, t => (BlockServer.Damaged(t), BlockServer.NotOver(t).Count), ct).ConfigureAwait(false);
                foreach (var id in runs) await say.WriteLineAsync($"run {id}").ConfigureAwait(false);
                foreach (var k in versions) await say.WriteLineAsync($"flow {k.Flow}@{k.Version}").ConfigureAwait(false);
                await say.WriteLineAsync($"open runs: {open}; damaged runs: {runs.Count}; damaged versions: {versions.Count}").ConfigureAwait(false);
                return runs.Count + versions.Count > 0 ? 1 : 0;
            case ["write-mark", var flow, var version, var path]:
                string? json = null;
                try { json = BrainFlowCatalog.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), $"{flow}/{version}.json").BlocksJson; }
                catch (Exception ex) when (!ct.IsCancellationRequested) { await say.WriteLineAsync($"the flow file can't be read: {ex.GetType().Name}").ConfigureAwait(false); }
                return await SaidAsync(json is null ? "wrong_flow_file" : await tables.WorkAsync(BlockReads.All with { Alone = BlockAlone.Flows }, t => BlockServer.RepairMark(t, flow, version, json), ct).ConfigureAwait(false)).ConfigureAwait(false);
            case ["write-note", var id] when BlockWords.IsId(id):
                var person = await tables.LookAsync(BlockReads.Run(id), t => t.Run(id)?.Person, ct).ConfigureAwait(false);
                string? no;
                try { no = await tables.WorkAsync(BlockReads.RepairNote(id, person), t => BlockServer.RepairNote(t, id), ct).ConfigureAwait(false); }
                catch (PersonBusyException) { no = "account_being_deleted"; }
                return await SaidAsync(no).ConfigureAwait(false);
            default:
                await say.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }

        async Task<int> SaidAsync(string? refused)
        {
            await say.WriteLineAsync(refused is null ? "written" : $"nothing written: {refused}").ConfigureAwait(false);
            return refused is null ? 0 : 1;
        }
    }
}
