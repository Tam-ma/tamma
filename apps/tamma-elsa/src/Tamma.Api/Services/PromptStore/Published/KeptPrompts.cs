using Microsoft.EntityFrameworkCore;
using Tamma.Data;

namespace Tamma.Api.Services.PromptStore.Published;

/// <summary>The index of the last verified set: its number, its hash and the signed envelope.</summary>
public sealed record KeptPromptSet(long Seq, string PayloadSha256, string Envelope);

/// <summary>The last verified prompts, so that a restart works while the flow store cannot be reached.</summary>
public interface IKeptPrompts
{
    Task<KeptPromptSet?> FindSetAsync(string store, CancellationToken ct);

    /// <summary>The kept files with these hashes, by hash.</summary>
    Task<IReadOnlyDictionary<string, byte[]>> FindTextsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct);

    /// <summary>The kept file with this hash, when this store published it as this role's system prompt.</summary>
    Task<byte[]?> FindSystemPromptAsync(string store, string role, string sha256, CancellationToken ct);

    /// <summary>Keeps the files, the set and which files are the roles' system prompts together. False, and the set is left as it was, when a higher number, or another set with the same number, is kept.</summary>
    Task<bool> KeepAsync(string store, KeptPromptSet set, IReadOnlyDictionary<string, byte[]> texts, IReadOnlyDictionary<string, string> systemPrompts, CancellationToken ct);
}

/// <summary><see cref="IKeptPrompts"/> in the control-plane tables <c>kept_prompt_sets</c>, <c>kept_system_prompts</c> and <c>kept_prompts</c>.</summary>
public sealed class PostgresKeptPrompts(IDbContextFactory<ControlPlaneDbContext> contexts) : IKeptPrompts
{
    public async Task<KeptPromptSet?> FindSetAsync(string store, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.KeptPromptSets.AsNoTracking().Where(s => s.Store == store)
            .Select(s => new KeptPromptSet(s.Seq, s.PayloadSha256, s.Envelope)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> FindTextsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.KeptPrompts.AsNoTracking().Where(p => sha256s.Contains(p.Sha256))
            .ToDictionaryAsync(p => p.Sha256, p => p.Content, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> FindSystemPromptAsync(string store, string role, string sha256, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await (from known in db.KeptSystemPrompts
                      join text in db.KeptPrompts on known.Sha256 equals text.Sha256
                      where known.Store == store && known.Role == role && known.Sha256 == sha256
                      select text.Content).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> KeepAsync(string store, KeptPromptSet set, IReadOnlyDictionary<string, byte[]> texts, IReadOnlyDictionary<string, string> systemPrompts, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // In one order, so that two API processes keeping the same files wait for each other instead of deadlocking.
        foreach (var (sha256, content) in texts.OrderBy(t => t.Key, StringComparer.Ordinal))
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO kept_prompts ("Sha256", "Content") VALUES ({sha256}, {content})
                ON CONFLICT ("Sha256") DO UPDATE SET "Content" = EXCLUDED."Content"
                """, ct).ConfigureAwait(false);
        var kept = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO kept_prompt_sets ("Store", "Seq", "PayloadSha256", "Envelope")
            VALUES ({store}, {set.Seq}, {set.PayloadSha256}, {set.Envelope})
            ON CONFLICT ("Store") DO UPDATE
            SET "Seq" = EXCLUDED."Seq", "PayloadSha256" = EXCLUDED."PayloadSha256", "Envelope" = EXCLUDED."Envelope"
            WHERE kept_prompt_sets."Seq" < EXCLUDED."Seq"
               OR (kept_prompt_sets."Seq" = EXCLUDED."Seq" AND kept_prompt_sets."PayloadSha256" = EXCLUDED."PayloadSha256")
            """, ct).ConfigureAwait(false);
        if (kept == 1)
            foreach (var (role, sha256) in systemPrompts.OrderBy(p => p.Key, StringComparer.Ordinal))
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO kept_system_prompts ("Store", "Role", "Sha256") VALUES ({store}, {role}, {sha256}) ON CONFLICT DO NOTHING
                    """, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return kept == 1;
    }
}
