using System.Text.Json;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Core.CiHealth;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.CiHealth;

/// <summary>
/// Reads and writes the ci-health ledger. The ledger is the tenant's <c>CI.HEALTH.*</c>
/// events (DCB), so the flake record and the per-repo <c>main_red</c> flag need no table
/// of their own and every change is on the audit trail.
/// </summary>
public interface ICiHealthStore
{
    Task<CiHealthLedger> LoadAsync(Guid tenantId, string repository, CancellationToken ct = default);

    Task AppendAsync(Guid tenantId, string repository, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct = default);

    /// <summary>Pull requests Tamma merged into this repo recently, with their merge commits.</summary>
    Task<IReadOnlyList<TammaMerge>> RecentTammaMergesAsync(Guid tenantId, string repository, CancellationToken ct = default);

    /// <summary>True once Tamma has started an agent run on this repository.</summary>
    Task<bool> HasTammaRunAsync(Guid tenantId, string repository, CancellationToken ct = default);
}

/// <summary>The merge hold: Tamma does not merge into a repo while its main is red.</summary>
public interface ICiMergeHold
{
    /// <summary>True when Tamma must not merge this pull request now. Never blocks a person's merge (people merge on the platform).</summary>
    Task<bool> IsHeldAsync(Guid? tenantId, string repository, int issueNumber, CancellationToken ct = default);
}

public sealed class CiHealthStore : ICiHealthStore, ICiMergeHold
{
    /// <summary>Most ci-health events read per load (newest first). Months of history for one tenant.</summary>
    internal const int MaxEvents = 5000;
    private const int PageSize = 500;

    /// <summary>The git mediation event for a merge Tamma made.</summary>
    internal const string TammaMergeEventType = "GIT.PR_MERGED.SUCCESS";

    private readonly IEventRepository _events;
    private readonly TimeProvider _time;

    public CiHealthStore(IEventRepository events, TimeProvider? time = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _time = time ?? TimeProvider.System;
    }

    public async Task<CiHealthLedger> LoadAsync(Guid tenantId, string repository, CancellationToken ct = default)
    {
        var records = new List<CiHealthRecord>();
        long? cursor = null;
        var read = 0;
        while (read < MaxEvents)
        {
            ct.ThrowIfCancellationRequested();
            var (page, _) = await _events.QueryEventsAsync(
                tenantId, CiHealthEvents.Prefix, typeIsPrefix: true,
                correlationId: CiHealthEvents.LedgerKey(repository), actor: null, from: null, to: null,
                cursor: cursor, limit: PageSize).ConfigureAwait(false);
            if (page.Count == 0) break;
            read += page.Count;
            foreach (var e in page)
            {
                var record = ToRecord(e, repository);
                if (record is not null) records.Add(record);
            }
            if (page.Count < PageSize) break;
            cursor = page.Min(e => e.SequenceNumber);
        }
        return new CiHealthLedger(records);
    }

    public Task AppendAsync(Guid tenantId, string repository, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct = default)
        => _events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = type,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantId.ToString(),
                repository,
                correlationId = CiHealthEvents.LedgerKey(repository),
            }),
            Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
            Data = JsonSerializer.Serialize(data),
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        });

    public async Task<IReadOnlyList<TammaMerge>> RecentTammaMergesAsync(Guid tenantId, string repository, CancellationToken ct = default)
    {
        var (events, _) = await _events.QueryEventsAsync(
            tenantId, TammaMergeEventType, typeIsPrefix: false,
            correlationId: null, actor: null,
            from: _time.GetUtcNow().AddDays(-30), to: null,
            cursor: null, limit: 1000).ConfigureAwait(false);
        var merges = new List<TammaMerge>();
        foreach (var e in events)
        {
            if (!RepoMatches(ReadString(e.Tags, "repo") ?? ReadString(e.Tags, "repository"), repository)) continue;
            // A PR a person had already merged is not a Tamma merge.
            if (ReadBool(e.Data, "alreadyMerged")) continue;
            var sha = ReadString(e.Data, "mergeSha");
            var pr = ReadInt(e.Data, "prNumber");
            if (!string.IsNullOrEmpty(sha) && pr > 0) merges.Add(new TammaMerge(sha, pr));
        }
        return merges;
    }

    public async Task<bool> HasTammaRunAsync(Guid tenantId, string repository, CancellationToken ct = default)
    {
        long? cursor = null;
        for (var read = 0; read < MaxEvents; read += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            var (page, _) = await _events.QueryEventsAsync(
                tenantId, AgentDispatchEventTypes.RunTriggeredSuccess, typeIsPrefix: false,
                correlationId: null, actor: null, from: null, to: null,
                cursor: cursor, limit: PageSize).ConfigureAwait(false);
            if (page.Any(e => RepoMatches(ReadString(e.Tags, "repo"), repository))) return true;
            if (page.Count < PageSize) return false;
            cursor = page.Min(e => e.SequenceNumber);
        }
        return false;
    }

    public async Task<bool> IsHeldAsync(Guid? tenantId, string repository, int issueNumber, CancellationToken ct = default)
    {
        if (tenantId is not Guid tid || tid == Guid.Empty) return false;
        var ledger = await LoadAsync(tid, repository, ct).ConfigureAwait(false);
        return ledger.HoldsMerge(issueNumber);
    }

    /// <summary>Map one event to a ledger record, or null when it is for another repo.</summary>
    internal static CiHealthRecord? ToRecord(DomainEvent e, string repository)
    {
        if (!RepoMatches(ReadString(e.Tags, "repository"), repository)) return null;
        JsonElement data;
        try
        {
            data = JsonDocument.Parse(string.IsNullOrWhiteSpace(e.Data) ? "{}" : e.Data).RootElement;
        }
        catch (JsonException)
        {
            data = default;
        }
        IReadOnlyList<string>? jobs = null;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("jobs", out var j) && j.ValueKind == JsonValueKind.Array)
        {
            jobs = j.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
        }
        return new CiHealthRecord(
            e.Type,
            DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc),
            RunId: Str(data, "runId"),
            Sha: Str(data, "sha"),
            Job: Str(data, "job"),
            Jobs: jobs,
            IssueNumber: Int(data, "issueNumber"),
            Kind: Str(data, "kind"),
            LogTail: Str(data, "logTail"),
            Workflow: Str(data, "workflow"));
    }

    private static bool RepoMatches(string? a, string b) =>
        !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? ReadString(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Str(doc.RootElement, name);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ReadBool(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int ReadInt(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Int(doc.RootElement, name);
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static string? Str(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static int Int(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out n)) return n;
        return 0;
    }
}
