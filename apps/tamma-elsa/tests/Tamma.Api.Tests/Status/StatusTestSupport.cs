using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Status;
using Tamma.Core.Status;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// A tenant-partitioned in-memory <see cref="IEventRepository"/> that behaves like the real one
/// where it matters for isolation: reads are physically per tenant, an empty tenant id is
/// refused, and every queried tenant id is recorded so tests can assert no cross-tenant read.
/// </summary>
internal sealed class InMemoryTenantEventRepository : IEventRepository
{
    private readonly Dictionary<Guid, List<DomainEvent>> _byTenant = new();
    private long _seq;

    public List<Guid> QueriedTenants { get; } = new();
    public List<DomainEvent> Appended { get; } = new();
    public bool FailAppends { get; set; }

    public DomainEvent Add(Guid tenantId, string type, object? tags = null, object? data = null, DateTime? at = null)
    {
        var evt = new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = type,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(tags ?? new { }),
            Data = JsonSerializer.Serialize(data ?? new { }),
            CreatedAt = at ?? DateTime.UtcNow,
            SequenceNumber = ++_seq,
        };
        if (!_byTenant.TryGetValue(tenantId, out var list))
            _byTenant[tenantId] = list = new List<DomainEvent>();
        list.Add(evt);
        return evt;
    }

    public Task<DomainEvent> AppendAsync(DomainEvent evt)
    {
        if (FailAppends) throw new InvalidOperationException("append failed");
        Appended.Add(evt);
        if (evt.TenantId is { } tid)
        {
            evt.SequenceNumber = ++_seq;
            if (!_byTenant.TryGetValue(tid, out var list))
                _byTenant[tid] = list = new List<DomainEvent>();
            list.Add(evt);
        }
        return Task.FromResult(evt);
    }

    public Task<(IReadOnlyList<DomainEvent> Events, int? Total)> QueryEventsAsync(
        Guid tenantId, string? type, bool typeIsPrefix, string? correlationId, string? actor,
        DateTimeOffset? from, DateTimeOffset? to, long? cursor, int limit, bool includeTotal = false)
    {
        if (tenantId == Guid.Empty)
            throw new NotSupportedException("empty tenant: there is no cross-tenant read path");
        QueriedTenants.Add(tenantId);
        var rows = _byTenant.TryGetValue(tenantId, out var list) ? list : new List<DomainEvent>();
        IEnumerable<DomainEvent> q = rows.Where(e => e.TenantId == tenantId);
        if (type is not null)
            q = q.Where(e => typeIsPrefix ? e.Type.StartsWith(type, StringComparison.Ordinal) : e.Type == type);
        if (cursor is { } c)
            q = q.Where(e => e.SequenceNumber < c);
        var page = q.OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
        return Task.FromResult(((IReadOnlyList<DomainEvent>)page, (int?)null));
    }

    /// <summary>The prefixes the last exclusion query was given.</summary>
    public IReadOnlyList<string> LastExcludedPrefixes { get; private set; } = Array.Empty<string>();

    /// <summary>Filters inside the "query" like the real repository does (rows are never read then dropped).</summary>
    public Task<IReadOnlyList<DomainEvent>> QueryRecentExcludingTypePrefixesAsync(
        Guid tenantId, IReadOnlyList<string> excludedTypePrefixes, int limit)
    {
        if (tenantId == Guid.Empty)
            throw new NotSupportedException("empty tenant: there is no cross-tenant read path");
        QueriedTenants.Add(tenantId);
        LastExcludedPrefixes = excludedTypePrefixes.ToList();
        var rows = _byTenant.TryGetValue(tenantId, out var list) ? list : new List<DomainEvent>();
        var page = rows
            .Where(e => e.TenantId == tenantId)
            .Where(e => !excludedTypePrefixes.Any(p => e.Type.StartsWith(p, StringComparison.Ordinal)))
            .OrderByDescending(e => e.SequenceNumber)
            .Take(limit)
            .ToList();
        return Task.FromResult<IReadOnlyList<DomainEvent>>(page);
    }

    public Task<DomainEvent?> GetByIdAsync(Guid id) => throw new NotSupportedException();
    public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit) => throw new NotSupportedException();
    public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => throw new NotSupportedException();
    public Task ClearAsync(Guid tenantId) => throw new NotSupportedException();
    public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(Guid? tenantId, string? type, int? issueNumber, int limit, int offset) => throw new NotSupportedException();
    public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(Guid tenantId, string? typePrefix, int limit, int offset) => throw new NotSupportedException();
}

/// <summary>A reader that returns canned records (or fails), recording the context it was given.</summary>
internal sealed class FakeStatusReader : IStatusSourceReader
{
    private readonly Func<StatusSourceContext, IReadOnlyList<GatheredSource>> _read;

    public FakeStatusReader(string name, IReadOnlyList<LiveSourceKind> kinds, Func<StatusSourceContext, IReadOnlyList<GatheredSource>> read)
    {
        Name = name;
        Kinds = kinds;
        _read = read;
    }

    public string Name { get; }
    public IReadOnlyList<LiveSourceKind> Kinds { get; }
    public List<StatusSourceContext> Contexts { get; } = new();
    public bool Throw { get; set; }
    public string? Truncated { get; set; }

    public Task<StatusSourceRead> ReadAsync(StatusSourceContext ctx, CancellationToken ct)
    {
        Contexts.Add(ctx);
        if (Throw) throw new InvalidOperationException("reader failed (secret=hunter2-should-not-be-logged-by-the-job)");
        return Task.FromResult(new StatusSourceRead(_read(ctx), Truncated));
    }

    public static GatheredSource Source(
        string id, string key, LiveSourceKind kind, string state, string title,
        SourceTier tier = SourceTier.Live, string? waitingOn = null, string summary = "",
        DateTimeOffset? at = null, string? link = null) => new()
    {
        SourceId = id,
        ReadInRunId = "ignored-the-job-stamps-the-run",
        EntityKey = key,
        Kind = kind,
        Tier = tier,
        Seq = 1,
        RecordedAt = at ?? DateTimeOffset.Parse("2026-12-18T12:00:00Z"),
        State = state,
        Title = title,
        Summary = summary,
        WaitingOn = waitingOn,
        Link = link ?? $"https://dash.example/events/{(uint)id.GetHashCode() % 1000 + 1}",
    };
}

/// <summary>Captures formatted log lines so tests can assert what is (not) logged.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Lines.Add($"{logLevel}: {formatter(state, exception)}");
        if (exception is not null)
            Lines.Add($"{logLevel}: EXCEPTION {exception.GetType().Name}: {exception.Message}");
    }
}
