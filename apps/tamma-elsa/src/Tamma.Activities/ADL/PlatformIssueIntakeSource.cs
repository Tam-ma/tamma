using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Core.Acceptance;
using Tamma.Core.Documents.Types;
using Tamma.Core.Tracking;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 44-7 AC1–AC5 (D1/D2/D4/D5) — platform-issue intake source over
/// <c>GET /api/engine/issues</c>.
///
/// <para>Deserializes the real <c>{ issues, total }</c> envelope via
/// <see cref="EngineIssuesResponse"/> (rejecting non-numeric platform numbers
/// loudly), sets <see cref="WorkItem.Source"/> = <c>platform-issue</c>, and
/// stamps <see cref="WorkItem.Key"/> = <c>{repository}#{number}</c> — byte-identical
/// to <c>CreationBindingHelper.DeriveIssueId</c> so zero existing lineage moves.</para>
/// </summary>
public sealed class PlatformIssueIntakeSource : IWorkIntakeSource
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<PlatformIssueIntakeSource>? _logger;

    public WorkIntakeSourceKind Kind => WorkIntakeSourceKind.PlatformIssue;

    public PlatformIssueIntakeSource(
        IHttpClientFactory? httpClientFactory,
        IConfiguration? configuration,
        ILogger<PlatformIssueIntakeSource>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Byte-identical platform issue key format matching
    /// <c>CreationBindingHelper.DeriveIssueId</c> and
    /// <c>PlanBindingHelper.DeriveIssueId</c> (<c>{repository}#{number}</c>).
    /// </summary>
    public static string FormatPlatformKey(string? repository, int issueNumber) =>
        $"{repository ?? string.Empty}#{issueNumber}";

    /// <summary>
    /// Pages through every open issue and adds the parent number of each one that says
    /// "Part of #N". Only an empty page ends the list: a short page is not proof (platforms
    /// cap page sizes, and GitHub drops pull requests after paging). False when a page cannot
    /// be read or the list runs past <see cref="MaxOpenIssuePages"/>: then no parent counts
    /// as done (fail closed).
    /// </summary>
    private static async Task<bool> AddOpenChildParentsAsync(
        HttpClient httpClient, string baseUrl, string repository, HashSet<int> openChildParents, CancellationToken ct)
    {
        const int pageSize = 100;
        for (var page = 1; page <= MaxOpenIssuePages; page++)
        {
            using var response = await httpClient.GetAsync(
                $"{baseUrl}/api/engine/issues?repo={Uri.EscapeDataString(repository)}&state=open&per_page={pageSize}&page={page}",
                ct);
            if (!response.IsSuccessStatusCode) return false;
            var json = await response.Content.ReadAsStringAsync(ct);
            var issues = JsonSerializer.Deserialize<EngineIssuesResponse>(json, s_jsonOptions)?.Issues;
            if (issues is null) return false;
            foreach (var issue in issues)
                if (TriageLabels.ParentNumber(issue.Body) is { } parent)
                    openChildParents.Add(parent);
            if (issues.Count == 0) return true;
        }
        return false;
    }

    /// <summary>The most pages of open issues read when checking a split parent's children.</summary>
    public const int MaxOpenIssuePages = 50;

    public async Task<WorkIntakeResult> FetchAsync(WorkIntakeQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var callbackUrl = _configuration?["Engine:CallbackUrl"];
        if (string.IsNullOrWhiteSpace(callbackUrl) || _httpClientFactory is null)
        {
            _logger?.LogWarning("No Engine:CallbackUrl configured for platform-issue intake");
            return new WorkIntakeResult([], 0, Failed: false);
        }

        var candidates = new List<WorkItem>();
        var untriaged = 0;

        try
        {
            var httpClient = _httpClientFactory.CreateClient("tamma-engine");
            if (!string.IsNullOrWhiteSpace(query.TenantId))
                httpClient.DefaultRequestHeaders.Add("X-Tenant-Id", query.TenantId);
            var baseUrl = callbackUrl.TrimEnd('/');
            var autoLabels = query.AutoLabels ?? Array.Empty<string>();
            var excludeLabels = query.ExcludeLabels ?? Array.Empty<string>();
            // Triage-owned stops. A split parent is handled below: it waits for its children.
            var blocked = new[] { TriageLabels.Triaging, TriageLabels.NeedsHuman, TriageLabels.Error };
            var splitParents = new List<WorkItem>();
            var openChildParents = new HashSet<int>();

            // The platform's labels filter is an AND, but any one trigger label marks an
            // issue for Tamma: read each label on its own and merge (Story 18-4 AC5).
            var labelQueries = autoLabels.Length > 0 ? autoLabels.Select(l => new[] { l }).ToArray() : [autoLabels];
            var seen = new HashSet<int>();
            var labelled = new List<WorkItem>();
            foreach (var labelSet in labelQueries)
            {
                var response = await httpClient.GetAsync(
                    $"{baseUrl}/api/engine/issues?repo={Uri.EscapeDataString(query.Repository)}&labels={string.Join(",", labelSet.Select(Uri.EscapeDataString))}",
                    ct);

                if (!response.IsSuccessStatusCode)
                {
                    var err = $"Engine issues fetch failed with HTTP {(int)response.StatusCode}";
                    _logger?.LogError("{Error}", err);
                    return new WorkIntakeResult([], 0, Failed: true, Error: err);
                }

                var json = await response.Content.ReadAsStringAsync(ct);
                var page = JsonSerializer.Deserialize<EngineIssuesResponse>(json, s_jsonOptions);
                foreach (var issue in page?.Issues ?? [])
                    if (seen.Add(issue.Number)) labelled.Add(issue);
            }
            var envelope = new EngineIssuesResponse { Issues = labelled };
            if (envelope?.Issues is { Count: > 0 } issues)
            {
                foreach (var issue in issues)
                {
                    // Any open issue that says "Part of #N" keeps parent N waiting.
                    if (TriageLabels.ParentNumber(issue.Body) is { } parent)
                        openChildParents.Add(parent);
                    if (issue.Labels.Any(l => excludeLabels.Contains(l, StringComparer.OrdinalIgnoreCase)
                        || blocked.Contains(l, StringComparer.OrdinalIgnoreCase)))
                        continue;
                    if (!string.IsNullOrEmpty(issue.Assignee) && issue.Assignee != query.BotAssignee)
                        continue;

                    issue.Priority = SelectWorkItemActivity.ResolvePriority(issue.Labels);
                    issue.Type = "issue";
                    issue.Source = WorkIntakeSourceKind.PlatformIssue;
                    issue.Key = FormatPlatformKey(query.Repository, issue.Number);
                    if (TriageLabels.IsSplitParent(issue.Labels))
                        splitParents.Add(issue);
                    else
                        candidates.Add(issue);
                }
            }


            var untriagedResponse = await httpClient.GetAsync(
                $"{baseUrl}/api/engine/issues?repo={Uri.EscapeDataString(query.Repository)}&state=open",
                ct);

            if (untriagedResponse.IsSuccessStatusCode)
            {
                var untriagedJson = await untriagedResponse.Content.ReadAsStringAsync(ct);
                var allIssues = JsonSerializer.Deserialize<EngineIssuesResponse>(untriagedJson, s_jsonOptions)?.Issues;
                if (allIssues is not null)
                    untriaged = allIssues.Count(i => !TriageLabels.SkipTriage(i.Labels));
            }

            var dependencies = candidates.ToDictionary(c => c.Number, c => TriageLabels.BlockedByNumbers(c.Body));
            if (dependencies.Values.Any(ids => ids.Count > 0))
            {
                // Only a confirmed closed issue unblocks a child. The first page of open
                // issues is insufficient to tell whether an older blocker is still open.
                var remaining = dependencies.Values.SelectMany(ids => ids).ToHashSet();
                var closed = new HashSet<int>();
                const int pageSize = 100;
                for (var page = 1; remaining.Count > 0; page++)
                {
                    using var closedResponse = await httpClient.GetAsync(
                        $"{baseUrl}/api/engine/issues?repo={Uri.EscapeDataString(query.Repository)}&state=closed&per_page={pageSize}&page={page}",
                        ct);
                    if (!closedResponse.IsSuccessStatusCode) break;
                    var closedJson = await closedResponse.Content.ReadAsStringAsync(ct);
                    var closedIssues = JsonSerializer.Deserialize<EngineIssuesResponse>(closedJson, s_jsonOptions)?.Issues;
                    if (closedIssues is null) break;
                    foreach (var issue in closedIssues)
                        if (remaining.Remove(issue.Number))
                            closed.Add(issue.Number);
                    if (closedIssues.Count < pageSize) break;
                }
                candidates.RemoveAll(c => dependencies[c.Number].Any(id => !closed.Contains(id)));
            }

            // A split parent is never worked as an issue. Once no child is open, it goes to
            // final acceptance (split-parent-acceptance), which closes it or hands it to a person.
            var waiting = splitParents.Where(p => !openChildParents.Contains(p.Number)).ToList();
            if (waiting.Count > 0 && await AddOpenChildParentsAsync(httpClient, baseUrl, query.Repository, openChildParents, ct))
            {
                foreach (var parent in waiting.Where(p => !openChildParents.Contains(p.Number)))
                {
                    parent.Type = SplitParentAcceptance.WorkItemType;
                    candidates.Add(parent);
                }
            }

            return new WorkIntakeResult(candidates, untriaged, Failed: false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error fetching platform-issue candidates from engine");
            return new WorkIntakeResult([], 0, Failed: true, Error: ex.Message);
        }
    }
}
