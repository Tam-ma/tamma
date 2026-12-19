using Tamma.Api.Services.Chat;
using Tamma.Core.Status;

namespace Tamma.Api.Services.Status;

/// <summary>
/// Gather: the asking user's own chat conversations (Desktop's <c>gather_thread_notes</c>). The
/// projection is keyed by <c>(tenant, user)</c> and re-verifies the user tag in memory, so one
/// person's threads are never read for another. The conversation that holds the status question
/// itself is left out. A thread is information, not a state: it is listed under Other.
/// </summary>
public sealed class ThreadHistoryStatusReader : IStatusSourceReader
{
    public const int ConversationRows = 50;

    private readonly ChatHistoryProjection _chat;

    public ThreadHistoryStatusReader(ChatHistoryProjection chat)
    {
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
    }

    public string Name => "thread-history";

    public IReadOnlyList<LiveSourceKind> Kinds { get; } = [LiveSourceKind.ThreadHistory];

    public async Task<StatusSourceRead> ReadAsync(StatusSourceContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.TenantId == Guid.Empty || ctx.UserId == Guid.Empty)
            return new StatusSourceRead(Array.Empty<GatheredSource>());

        var conversations = await _chat
            .ListConversationsAsync(ctx.TenantId, ctx.UserId, ConversationRows, ct).ConfigureAwait(false);

        var sources = new List<GatheredSource>();
        foreach (var c in conversations)
        {
            if (c.ConversationId == ctx.ConversationId)
                continue;
            if (!StatusClassifier.MatchesSubject(ctx.SubjectTokens, c.LastSnippet))
                continue;

            sources.Add(new GatheredSource
            {
                SourceId = $"thread:{c.ConversationId:D}",
                ReadInRunId = ctx.RunId,
                EntityKey = $"thread:chat:{c.ConversationId:D}",
                Kind = LiveSourceKind.ThreadHistory,
                Tier = SourceTier.Live,
                Seq = c.MessageCount,
                RecordedAt = c.LastActivityAt,
                State = "noted",
                Title = "chat conversation",
                Summary = c.LastSnippet,
                Link = ctx.Links.Conversation(c.ConversationId),
            });
        }
        return new StatusSourceRead(
            sources,
            conversations.Count >= ConversationRows ? $"Searched the newest {ConversationRows} conversations only." : null);
    }
}
