using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.BrainCell;

namespace Tamma.Activities.Documents;

/// <summary>
/// Story 39-10 (AC4, Design Decisions D2/D4) — the ONE canonical, tenant-folded
/// bookmark-name builder every lifecycle suspend point routes through, generalizing
/// the proven Clarify/Design/Merge per-workflow builders into a single reuse.
///
/// <para><b>One core, two sanctioned key shapes (D2).</b> <see cref="Compose"/> is
/// the single composition core — <c>{gate}-{norm(tenant)}-{norm(seg)}…</c> with every
/// segment (the tenant included) run through the SAME
/// <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/> transform used by the
/// merge/design gates, so suspend and resume compute byte-identical names and a
/// cross-tenant resume can never resolve another tenant's bookmark (IDOR guard). Two
/// typed wrappers sit on top:
/// <list type="bullet">
///   <item><see cref="ForStageGate"/> — the AC4 domain-keyed shape
///   <c>(tenantId, issueId, documentType, gate)</c>, for lifecycle stage gates that
///   must be recomputable from durable domain coordinates alone.</item>
///   <item><see cref="ForDecisionSession"/> — the 39-8 accept-gate shape
///   <c>(tenantId, sessionId)</c> where the 128-bit session id carries the
///   unguessability. It is byte-identical to
///   <see cref="WaitForDocumentDecisionActivity.DecisionBookmarkName"/> (which now
///   delegates here). Determinism still holds: the session id is persisted in
///   <c>LifecycleState</c> and on <c>APPROVAL.REQUESTED</c>, so a post-deploy resume
///   recomputes the same name from durable state.</item>
/// </list></para>
/// </summary>
public static class LifecycleBookmarks
{
    /// <summary>
    /// The composition core (D2). Prefixes the <paramref name="gate"/> then appends
    /// the tenant segment and every remaining <paramref name="segments"/> entry, each
    /// normalized via <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/> so
    /// hostile characters can't break the delimiter scheme or smuggle a collision.
    /// </summary>
    public static string Compose(string gate, string? tenantId, params string[] segments)
    {
        var parts = new List<string>(segments.Length + 2)
        {
            gate,
            WaitForMergeApprovalActivity.NormalizeSegment(tenantId),
        };
        foreach (var segment in segments)
            parts.Add(WaitForMergeApprovalActivity.NormalizeSegment(segment));
        return string.Join("-", parts);
    }

    /// <summary>
    /// The AC4 domain-keyed stage-gate name: same
    /// <c>(tenantId, issueId, documentTypeKey, gate)</c> → same name on suspend and
    /// resume, recomputable from domain coordinates alone.
    /// </summary>
    public static string ForStageGate(string? tenantId, string issueId, string documentTypeKey, string gate)
        => Compose(gate, tenantId, issueId, documentTypeKey);

    /// <summary>
    /// The 39-8 accept-gate name, byte-identical to the pre-39-10
    /// <c>document-decision-{norm(tenant)}-{session}</c> form. NOTE: the session id is
    /// appended RAW (not through <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/>)
    /// so the output matches 39-8's original builder exactly — a Guid's canonical
    /// string form is already delimiter-safe and unguessable, and the byte-parity pin
    /// guards this.
    /// </summary>
    public static string ForDecisionSession(string? tenantId, Guid sessionId)
    {
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        return $"document-decision-{tenant}-{sessionId}";
    }

    /// <summary>
    /// Story 39-13 (D3) — the generic domain-input gate name
    /// (<c>document-input-{tenant}-{session}</c>), mirroring
    /// <see cref="ForDecisionSession"/>'s shape. Used by
    /// <c>WaitForDocumentInputActivity</c> and <c>DocumentInputResumeEndpoint</c> so the
    /// Clarify wait-for-answers gate (and any future domain-input gate) suspend and resume
    /// compute byte-identical names. The session id is appended RAW (a Guid is already
    /// delimiter-safe and unguessable); the tenant is normalized so a cross-tenant resume
    /// can never resolve another tenant's gate.
    /// </summary>
    public static string ForDocumentInput(string? tenantId, Guid sessionId)
    {
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        return $"document-input-{tenant}-{sessionId}";
    }

    /// <summary>
    /// The issue-reply name (<c>issue-reply-{tenant}-{repo}-{issue}</c>): a second resume path
    /// on <c>WaitForDocumentInputActivity</c>, armed when the wait is tied to an issue. The
    /// issue-comment webhook knows only the tenant, repo and issue — not the session id — so it
    /// resumes the wait by this name. Every segment goes through <see cref="Compose"/>, so
    /// another tenant can never compute it.
    /// </summary>
    /// <remarks>Unlike <see cref="Compose"/>, the segments are escaped INJECTIVELY
    /// (<see cref="EscapeSegment"/>): <c>org/my-repo</c> and <c>org/my_repo</c> are different
    /// repos and must never share a wait. Case is folded because the platforms treat repo
    /// paths case-insensitively and webhooks may report a different case.</remarks>
    public static string ForIssueReply(string? tenantId, string? repository, int issueNumber)
        => $"{IssueReplyGate}-{EscapeSegment(tenantId)}-{EscapeSegment(repository)}-"
           + issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string ForIssueAcceptance(string? tenantId, string? repository, int issueNumber)
        => "accept-" + ForIssueReply(tenantId, repository, issueNumber);

    /// <summary>
    /// Collision-free segment escape: lower-cased <c>[a-z0-9]</c> stay as they are; every other
    /// character becomes <c>_</c> plus the lower-case hex of each of its UTF-8 bytes. <c>_</c>
    /// itself is escaped, so the mapping is reversible (no two inputs share an output) and the
    /// output never contains the <c>-</c> delimiter. Empty → <c>none</c>.
    /// </summary>
    public static string EscapeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        var sb = new System.Text.StringBuilder();
        foreach (var rune in value.Trim().ToLowerInvariant().EnumerateRunes())
        {
            if (rune.Value is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append((char)rune.Value);
                continue;
            }
            Span<byte> bytes = stackalloc byte[4];
            var n = rune.EncodeToUtf8(bytes);
            for (var i = 0; i < n; i++) sb.Append('_').Append(bytes[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>The gate prefix of <see cref="ForIssueReply"/>.</summary>
    public const string IssueReplyGate = "issue-reply";

    /// <summary>
    /// Story 40-2 (AC2, D2) — the agent-run wait name
    /// (<c>agent-run-{tenant}-{repo}-{branch}-{session}</c>) used by
    /// <c>WaitForAgentRunActivity</c> on suspend and by the 40-3 resume side. Every
    /// segment goes through <see cref="Compose"/> (so through
    /// <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/>): the same four durable
    /// inputs give the same name on any pod, and two tenants never share a name.
    /// </summary>
    public static string ForAgentRun(string? tenantId, string repository, string branchName, string sessionId)
        => Compose(AgentRunGate, tenantId, repository, branchName, sessionId);

    /// <summary>Story 40-2 — the gate prefix of <see cref="ForAgentRun"/>.</summary>
    public const string AgentRunGate = "agent-run";

    /// <summary>
    /// The person's re-run of an agent run held after a <c>model_unavailable</c> stop (no
    /// other provider could take it). Same four inputs as <see cref="ForAgentRun"/>, so a
    /// caller stating tenant A only ever reaches tenant A's held run. Its own gate, never a
    /// prefix match of <see cref="AgentRunGate"/>, so the buffered-completion reconcile
    /// (which matches <c>agent-run-</c>) never sees it.
    /// </summary>
    public static string ForAgentRunRerun(string? tenantId, string repository, string branchName, string sessionId)
        => Compose(AgentRunRerunGate, tenantId, repository, branchName, sessionId);

    /// <summary>The gate prefix of <see cref="ForAgentRunRerun"/>.</summary>
    public const string AgentRunRerunGate = "agent-rerun";

    /// <summary>
    /// Story 39-10 (D4) — the CANONICAL-gate registry as production data: each
    /// sanctioned suspend-activity <see cref="Type"/> mapped to its gate prefix. The
    /// structural build gate walks built graphs for activity nodes whose type is in
    /// this dictionary — so "non-canonical bookmark name" becomes "suspend activity
    /// type not in the registry", with no string-matching of names at test time.
    /// Seeded with 39-8's <see cref="WaitForDocumentDecisionActivity"/>; the legacy
    /// Clarify/Design/Merge waits stay OUT (their workflows are allowlisted, and
    /// 39-13+ migrations retire them).
    /// </summary>
    public static IReadOnlyDictionary<Type, string> CanonicalSuspendActivities { get; } =
        new Dictionary<Type, string>
        {
            [typeof(WaitForDocumentDecisionActivity)] = "document-decision",
            // Story 39-13 (D3) — the generic domain-input gate (Clarify's wait-for-answers
            // rides this; the legacy WaitForClarifyingAnswersActivity is retired).
            [typeof(WaitForDocumentInputActivity)] = "document-input",
            // Story 40-2 (AC6, D7) — the coding step's durable agent-run wait.
            [typeof(WaitForAgentRunActivity)] = AgentRunGate,
            // Wave 15A — the tamma-brain cell's per-step client wait. Its bookmark is
            // resumed by id (the sealed bookmark_token), never by a recomputed name.
            [typeof(WaitForDesktopStepActivity)] = BrainStepGate,
            // Story 41-31 — emergency-rollback's human gate (bounded by a durable timeout).
            [typeof(Tamma.Activities.ADL.WaitForRollbackApprovalActivity)] = Tamma.Activities.ADL.WaitForRollbackApprovalActivity.Gate,
        };

    /// <summary>Wave 15A — the gate prefix of <see cref="WaitForDesktopStepActivity"/>.</summary>
    public const string BrainStepGate = "brain-step";
}
