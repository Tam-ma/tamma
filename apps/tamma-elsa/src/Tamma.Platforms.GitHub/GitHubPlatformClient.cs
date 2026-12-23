using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;
using Tamma.Platforms.GitHub.Dtos;

namespace Tamma.Platforms.GitHub;

/// <summary>
/// Epic 31 P1 stage 2 — <see cref="IGitPlatformClient"/> backed by the
/// GitHub REST v3 + GraphQL v4 APIs, directly over
/// <see cref="GitHubHttpClient"/>. This is the ABSORBED implementation
/// (execution plan §2's "the GitHub driver ABSORBS the live client"):
/// the REST bodies were ported down from
/// <c>Tamma.Api/Services/GitHubIntegrationService.cs</c> (branch / PR /
/// merge / comments / issues / labels / releases / commits /
/// file-changes and the GraphQL set-draft at its lines 661-709) and
/// re-shaped onto the platform-neutral no-throw
/// <see cref="PlatformResult{T}"/> contract. <c>Tamma.Api</c> is NOT
/// referenced — the absorption goes down the layering, never across.
///
/// <para>Error classification parity: HTTP failures map through
/// <see cref="GitHubErrorMapper"/> to the same coarse classes the live
/// path's status-prefixed strings produce (404 → NotFound, 403
/// rate-limit vs permission, 422 validation/already-exists, 409
/// conflict) so the P2 mediation swap is behavior-identical.</para>
///
/// <para>Pagination: GitHub's max <c>per_page</c> is 100. List
/// helpers loop <c>page=1,2,…</c> until a partial page returns.</para>
/// </summary>
public sealed class GitHubPlatformClient : IGitPlatformClient
{
    private const int PageSize = 100;
    /// <summary>Commit listing mirrors the absorbed live path's
    /// <c>per_page=20</c> "recent commits" read.</summary>
    private const int CommitPageSize = 20;

    private readonly GitHubHttpClient _http;
    private readonly string _host;
    private readonly bool _appMode;
    private readonly ILogger _logger;

    internal GitHubPlatformClient(
        GitHubHttpClient http,
        string host,
        bool appMode = false,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _http = http;
        _host = host;
        _appMode = appMode;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Hostname (e.g. <c>github.com</c>) the driver was constructed
    /// for — used to populate <see cref="Repo.Host"/>; test helper.
    /// </summary>
    public string Host => _host;

    // ================================================================
    // Repo / branch / file reads
    // ================================================================

    /// <inheritdoc />
    public async Task<PlatformResult<Repo>> GetRepoAsync(
        string owner, string repoName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        var result = await _http
            .GetJsonAsync<GitHubRepoDto>($"/repos/{Encode(owner)}/{Encode(repoName)}", ct)
            .ConfigureAwait(false);
        return result.Map(MapRepo);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<Branch>>> ListRepoBranchesAsync(
        string owner, string repoName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        var aggregate = new List<Branch>();
        var page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/branches?per_page={PageSize}&page={page}";
            var result = await _http.GetJsonAsync<List<GitHubBranchDto>>(path, ct).ConfigureAwait(false);
            switch (result)
            {
                case PlatformResult<List<GitHubBranchDto>>.Ok ok:
                    foreach (var b in ok.Value) aggregate.Add(MapBranch(b));
                    if (ok.Value.Count < PageSize)
                    {
                        return PlatformResult<IReadOnlyList<Branch>>.FromOk(aggregate);
                    }
                    page++;
                    break;
                case PlatformResult<List<GitHubBranchDto>>.Failed failed:
                    return PlatformResult<IReadOnlyList<Branch>>.FromError(failed.Error);
                case PlatformResult<List<GitHubBranchDto>>.ServiceUnavailable:
                    return PlatformResult<IReadOnlyList<Branch>>.FromServiceUnavailable();
                default:
                    throw new InvalidOperationException("unhandled result variant");
            }
        }
    }

    /// <inheritdoc />
    public async Task<PlatformResult<byte[]>> GetFileContentAsync(
        GetFileContentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}" +
                   $"/contents/{EncodePath(request.Path)}?ref={Encode(request.Ref)}";
        var result = await _http.GetJsonAsync<GitHubContentsDto>(path, ct).ConfigureAwait(false);
        // Not Map: decoding can now FAIL typed (not_a_file / file_too_large /
        // decode_failed) instead of silently answering Ok(empty) — Epic 31
        // review: a >1MB file read as Ok(byte[0]) let callers proceed as if
        // the file were empty. (A directory path never reaches the decoder:
        // GitHub answers a JSON ARRAY there, which the http client's
        // shape-mismatch guard maps to a typed response_shape_mismatch.)
        return result switch
        {
            PlatformResult<GitHubContentsDto>.Ok ok => DecodeContents(ok.Value),
            PlatformResult<GitHubContentsDto>.Failed failed =>
                PlatformResult<byte[]>.FromError(failed.Error),
            _ => PlatformResult<byte[]>.FromServiceUnavailable(),
        };
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<RepoEntry>>> ListDirectoryAsync(
        string owner, string repoName, string path, string @ref, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        // A directory path answers a JSON array (a file path answers an object, which the
        // shape-mismatch guard maps to a typed failure). GitHub lists up to 1000 entries.
        var dir = EncodePath(path ?? "");
        var url = $"/repos/{Encode(owner)}/{Encode(repoName)}/contents" +
                  (dir.Length == 0 ? "" : "/" + dir) + $"?ref={Encode(@ref)}";
        var result = await _http.GetJsonAsync<List<GitHubDirEntryDto>>(url, ct).ConfigureAwait(false);
        return result switch
        {
            PlatformResult<List<GitHubDirEntryDto>>.Ok ok => PlatformResult<IReadOnlyList<RepoEntry>>.FromOk(
                ok.Value
                    .Where(e => !string.IsNullOrEmpty(e.Name))
                    .Select(e => new RepoEntry(e.Name!, e.Path ?? e.Name!, e.Type ?? "file"))
                    .ToList()),
            PlatformResult<List<GitHubDirEntryDto>>.Failed failed =>
                PlatformResult<IReadOnlyList<RepoEntry>>.FromError(failed.Error),
            _ => PlatformResult<IReadOnlyList<RepoEntry>>.FromServiceUnavailable(),
        };
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Branch>> CreateBranchAsync(
        CreateBranchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // POST /repos/{o}/{r}/git/refs — absorbed from the live
        // CreateGitHubBranchAsync (callers supply the source SHA per the
        // interface contract, so the live path's base-ref resolution
        // dance is not needed here).
        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/git/refs";
        var body = new
        {
            @ref = $"refs/heads/{request.NewBranchName}",
            sha = request.FromSha,
        };
        var result = await _http.PostJsonAsync<GitHubRefDto>(path, body, ct).ConfigureAwait(false);
        return result.Map(dto => new Branch(
            Name: request.NewBranchName,
            Sha: dto.Object?.Sha ?? request.FromSha,
            Protected: false));
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Branch>> GetBranchAsync(
        string owner, string repoName, string branchName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        // GET /repos/{o}/{r}/branches/{branch} — the live path's
        // BranchExistsAsync probe (404 = absent).
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/branches/{EncodePath(branchName)}";
        var result = await _http.GetJsonAsync<GitHubBranchDto>(path, ct).ConfigureAwait(false);
        return result.Map(MapBranch);
    }

    /// <inheritdoc />
    public Task<PlatformResult<bool>> DeleteBranchAsync(
        string owner, string repoName, string branchName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        // DELETE /repos/{o}/{r}/git/refs/heads/{branch} → 204 (the live
        // DeleteGitHubBranchAsync shape).
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/git/refs/heads/{EncodePath(branchName)}";
        return _http.SendNoContentAsync(HttpMethod.Delete, path, body: null, ct);
    }

    // ================================================================
    // Story 40-1 AC7 — atomic multi-file commit (Git Data API)
    // ================================================================

    /// <inheritdoc />
    /// <remarks>
    /// Git Data API, not the Contents API: the Contents API is one commit
    /// PER FILE (a half-written set is observable between calls) and cannot
    /// set the executable bit. Sequence: read the branch ref → read its
    /// commit's tree → one blob per file (base64, so bytes survive verbatim)
    /// → a tree on top of the base tree → a commit → fast-forward the ref
    /// (<c>force: false</c>, so a concurrent push fails loud instead of being
    /// overwritten). Any failing step returns its typed error; nothing is
    /// visible on the branch until the final ref update succeeds.
    /// <para>Writing under <c>.github/workflows/</c> additionally needs the
    /// App's <c>workflows: write</c> permission — GitHub answers 403/404 on
    /// the ref update otherwise, which surfaces here as that typed error.</para>
    /// </remarks>
    public async Task<PlatformResult<FileCommit>> CommitFilesAsync(
        CommitFilesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RepoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Message);
        ArgumentNullException.ThrowIfNull(request.Files);
        if (request.Files.Count == 0)
            throw new ArgumentException("at least one file is required", nameof(request));

        var repoPath = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}";
        var refPath = $"{repoPath}/git/refs/heads/{EncodePath(request.Branch)}";

        // 1. Branch tip.
        var head = await _http.GetJsonAsync<GitHubRefDto>(
            $"{repoPath}/git/ref/heads/{EncodePath(request.Branch)}", ct).ConfigureAwait(false);
        if (head is not PlatformResult<GitHubRefDto>.Ok { Value.Object.Sha: { Length: > 0 } parentSha })
            return Propagate<GitHubRefDto, FileCommit>(head, "branch ref has no object sha");

        // 2. The tip commit's tree (the base the new tree layers onto).
        var parent = await _http.GetJsonAsync<GitHubGitCommitDto>(
            $"{repoPath}/git/commits/{Encode(parentSha)}", ct).ConfigureAwait(false);
        if (parent is not PlatformResult<GitHubGitCommitDto>.Ok { Value.Tree.Sha: { Length: > 0 } baseTreeSha })
            return Propagate<GitHubGitCommitDto, FileCommit>(parent, "parent commit has no tree sha");

        // 3. One blob per file.
        var entries = new List<object>(request.Files.Count);
        foreach (var file in request.Files)
        {
            var blob = await _http.PostJsonAsync<GitHubShaDto>(
                $"{repoPath}/git/blobs",
                new { content = Convert.ToBase64String(file.Content), encoding = "base64" },
                ct).ConfigureAwait(false);
            if (blob is not PlatformResult<GitHubShaDto>.Ok { Value.Sha: { Length: > 0 } blobSha })
                return Propagate<GitHubShaDto, FileCommit>(blob, "blob create returned no sha");
            entries.Add(new
            {
                path = file.Path.TrimStart('/'),
                mode = file.Executable ? "100755" : "100644",
                type = "blob",
                sha = blobSha,
            });
        }

        // 4. Tree.
        var tree = await _http.PostJsonAsync<GitHubShaDto>(
            $"{repoPath}/git/trees", new { base_tree = baseTreeSha, tree = entries }, ct).ConfigureAwait(false);
        if (tree is not PlatformResult<GitHubShaDto>.Ok { Value.Sha: { Length: > 0 } treeSha })
            return Propagate<GitHubShaDto, FileCommit>(tree, "tree create returned no sha");

        // 5. Commit.
        var commit = await _http.PostJsonAsync<GitHubGitCommitDto>(
            $"{repoPath}/git/commits",
            new { message = request.Message, tree = treeSha, parents = new[] { parentSha } },
            ct).ConfigureAwait(false);
        if (commit is not PlatformResult<GitHubGitCommitDto>.Ok { Value.Sha: { Length: > 0 } commitSha } commitOk)
            return Propagate<GitHubGitCommitDto, FileCommit>(commit, "commit create returned no sha");

        // 6. Fast-forward the branch — the only step that makes the commit visible.
        var moved = await _http.PatchJsonAsync<GitHubRefDto>(
            refPath, new { sha = commitSha, force = false }, ct).ConfigureAwait(false);
        return moved switch
        {
            PlatformResult<GitHubRefDto>.Ok => PlatformResult<FileCommit>.FromOk(
                new FileCommit(commitSha, commitOk.Value.HtmlUrl)),
            _ => Propagate<GitHubRefDto, FileCommit>(moved, "ref update failed"),
        };
    }

    /// <summary>Carry a failed step's typed error into the caller's result
    /// type; an Ok that lacked the field the next step needs becomes a typed
    /// response-shape failure (never a throw).</summary>
    private static PlatformResult<TOut> Propagate<TIn, TOut>(PlatformResult<TIn> result, string shapeReason) =>
        result switch
        {
            PlatformResult<TIn>.Failed failed => PlatformResult<TOut>.FromError(failed.Error),
            PlatformResult<TIn>.Ok => PlatformResult<TOut>.FromError(
                new PlatformError.Unknown($"response_shape_mismatch: {shapeReason}")),
            _ => PlatformResult<TOut>.FromServiceUnavailable(),
        };

    // ================================================================
    // Pull requests
    // ================================================================

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PullRequest>>> ListOpenPullRequestsAsync(
        string owner, string repoName, string targetBranch, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBranch);

        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/pulls" +
                   $"?state=open&base={Encode(targetBranch)}&per_page=100";
        var result = await _http
            .GetJsonAsync<List<GitHubPullRequestDto>>(path, ct)
            .ConfigureAwait(false);
        return result.Map(list =>
        {
            IReadOnlyList<PullRequest> prs = list.Select(MapPullRequest).ToList();
            return prs;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PullRequest>>> ListOpenPullRequestsForBranchAsync(
        string owner, string repoName, string sourceBranch, string targetBranch,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBranch);

        // The live GetGitHubOpenPullRequestForBranchAsync lookup — head
        // filter wants owner:branch.
        var headFilter = $"{owner}:{sourceBranch}";
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/pulls" +
                   $"?state=open&head={Encode(headFilter)}&base={Encode(targetBranch)}&per_page=10";
        var result = await _http
            .GetJsonAsync<List<GitHubPullRequestDto>>(path, ct)
            .ConfigureAwait(false);
        return result.Map(list =>
        {
            IReadOnlyList<PullRequest> prs = list.Select(MapPullRequest).ToList();
            return prs;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> UpdatePullRequestAsync(
        UpdatePullRequestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var body = new Dictionary<string, object?>();
        if (request.Title is not null) body["title"] = request.Title;
        if (request.Body is not null) body["body"] = request.Body;

        var result = await _http
            .PatchJsonAsync<GitHubPullRequestDto>(
                PullPath(request.Owner, request.RepoName, request.PrNumber), body, ct)
            .ConfigureAwait(false);
        return result.Map(MapPullRequest);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> OpenPullRequestAsync(
        OpenPullRequestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Idempotency per 31-1 ADR §5 (the live path's
        // GetGitHubOpenPullRequestForBranchAsync shape): detect an
        // existing open PR for the same (head, base) pair first.
        var headFilter = $"{request.Owner}:{request.SourceBranch}";
        var lookupPath = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/pulls" +
                         $"?state=open&head={Encode(headFilter)}&base={Encode(request.TargetBranch)}&per_page=1";
        var existing = await _http
            .GetJsonAsync<List<GitHubPullRequestDto>>(lookupPath, ct)
            .ConfigureAwait(false);
        if (existing is PlatformResult<List<GitHubPullRequestDto>>.Ok existingOk
            && existingOk.Value.Count > 0)
        {
            _logger.LogInformation(
                "OpenPullRequestAsync returning existing PR {Number} for {Source}->{Target} (idempotent)",
                existingOk.Value[0].Number, request.SourceBranch, request.TargetBranch);
            return PlatformResult<PullRequest>.FromOk(MapPullRequest(existingOk.Value[0]));
        }

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/pulls";
        var body = new
        {
            title = request.Title,
            body = request.Body,
            head = request.SourceBranch,
            @base = request.TargetBranch,
            draft = request.IsDraft,
        };
        var result = await _http
            .PostJsonAsync<GitHubPullRequestDto>(path, body, ct)
            .ConfigureAwait(false);
        return result.Map(MapPullRequest);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> GetPullRequestAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);

        var result = await _http
            .GetJsonAsync<GitHubPullRequestDto>(PullPath(owner, repoName, prNumber), ct)
            .ConfigureAwait(false);
        return result.Map(MapPullRequest);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PrFile>>> ListPullRequestFilesAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);

        var aggregate = new List<PrFile>();
        var page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = $"{PullPath(owner, repoName, prNumber)}/files?per_page={PageSize}&page={page}";
            var result = await _http.GetJsonAsync<List<GitHubPrFileDto>>(path, ct).ConfigureAwait(false);
            switch (result)
            {
                case PlatformResult<List<GitHubPrFileDto>>.Ok ok:
                    foreach (var f in ok.Value) aggregate.Add(MapPrFile(f));
                    if (ok.Value.Count < PageSize)
                    {
                        return PlatformResult<IReadOnlyList<PrFile>>.FromOk(aggregate);
                    }
                    page++;
                    break;
                case PlatformResult<List<GitHubPrFileDto>>.Failed failed:
                    return PlatformResult<IReadOnlyList<PrFile>>.FromError(failed.Error);
                case PlatformResult<List<GitHubPrFileDto>>.ServiceUnavailable:
                    return PlatformResult<IReadOnlyList<PrFile>>.FromServiceUnavailable();
                default:
                    throw new InvalidOperationException("unhandled result variant");
            }
        }
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IssueComment>> CreatePullRequestReviewCommentAsync(
        CreatePullRequestReviewCommentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Absorbed from the live PostPullRequestReviewCommentAsync —
        // the request record carries the anchoring CommitSha, so the
        // live path's head-SHA fallback resolution is unnecessary.
        var path = $"{PullPath(request.Owner, request.RepoName, request.PrNumber)}/comments";
        var body = new
        {
            body = request.Body,
            commit_id = request.CommitSha,
            path = request.Path,
            line = request.Line,
            side = string.IsNullOrWhiteSpace(request.Side) ? "RIGHT" : request.Side,
        };
        var result = await _http.PostJsonAsync<GitHubCommentDto>(path, body, ct).ConfigureAwait(false);
        return result.Map(MapIssueComment);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> MergePullRequestAsync(
        MergePullRequestRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"{PullPath(request.Owner, request.RepoName, request.PrNumber)}/merge";
        var body = new Dictionary<string, object?>
        {
            ["merge_method"] = request.Method switch
            {
                MergeMethod.Merge => "merge",
                MergeMethod.Rebase => "rebase",
                _ => "squash",
            },
        };
        if (!string.IsNullOrWhiteSpace(request.CommitMessage))
        {
            body["commit_message"] = request.CommitMessage;
        }
        if (!string.IsNullOrWhiteSpace(request.ExpectedHeadSha))
        {
            // GitHub refuses the merge (409) unless the PR head is still this commit.
            body["sha"] = request.ExpectedHeadSha.Trim();
        }

        var mergeResult = await _http
            .PutJsonAsync<GitHubMergeResultDto>(path, body, ct)
            .ConfigureAwait(false);
        return mergeResult switch
        {
            // Only {merged: true} is a merge. Reading the PR back would not show the difference:
            // an open PR also has a merge_commit_sha, GitHub's trial merge.
            PlatformResult<GitHubMergeResultDto>.Ok { Value.Merged: false } => PlatformResult<PullRequest>.FromError(
                new PlatformError.InvalidRequest("not_mergeable", "GitHub answered without merging the pull request")),
            // Re-fetch the PR for the full record. The merge answer decides the state and the SHA:
            // the read can be a moment behind it.
            PlatformResult<GitHubMergeResultDto>.Ok merged => (await GetPullRequestAsync(
                request.Owner, request.RepoName, request.PrNumber, ct).ConfigureAwait(false))
                .Map(pr => pr with
                {
                    State = PullRequestState.Merged,
                    MergeCommitSha = !string.IsNullOrWhiteSpace(merged.Value.Sha) ? merged.Value.Sha
                        : pr.State == PullRequestState.Merged ? pr.MergeCommitSha : null,
                }),
            PlatformResult<GitHubMergeResultDto>.Failed failed =>
                PlatformResult<PullRequest>.FromError(failed.Error),
            PlatformResult<GitHubMergeResultDto>.ServiceUnavailable =>
                PlatformResult<PullRequest>.FromServiceUnavailable(),
            _ => throw new InvalidOperationException("unhandled merge result"),
        };
    }

    // ================================================================
    // Story 31-13 — PR lifecycle (absorbed from the live path's
    // PatchPullRequestStateAsync / RequestReviewersAsync /
    // SetPullRequestDraftAsync + the label endpoints).
    // ================================================================

    /// <inheritdoc />
    public Task<PlatformResult<PullRequest>> ClosePullRequestAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default) =>
        PatchPullStateAsync(owner, repoName, prNumber, "closed", ct);

    /// <inheritdoc />
    public Task<PlatformResult<PullRequest>> ReopenPullRequestAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default) =>
        PatchPullStateAsync(owner, repoName, prNumber, "open", ct);

    private async Task<PlatformResult<PullRequest>> PatchPullStateAsync(
        string owner, string repoName, string prNumber, string state, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);

        var result = await _http
            .PatchJsonAsync<GitHubPullRequestDto>(
                PullPath(owner, repoName, prNumber), new { state }, ct)
            .ConfigureAwait(false);
        return result.Map(MapPullRequest);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> RequestReviewersAsync(
        RequestReviewersRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"{PullPath(request.Owner, request.RepoName, request.PrNumber)}/requested_reviewers";
        var body = new Dictionary<string, object?>
        {
            ["reviewers"] = request.Reviewers,
        };
        if (request.TeamReviewers is { Count: > 0 })
        {
            body["team_reviewers"] = request.TeamReviewers;
        }
        // GitHub answers 201 with the updated PR object.
        var result = await _http
            .PostJsonAsync<GitHubPullRequestDto>(path, body, ct)
            .ConfigureAwait(false);
        return result.Map(MapPullRequest);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> AddPullRequestLabelsAsync(
        AddPullRequestLabelsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Labels ride the issue side of a PR (the live TryAddLabelsAsync
        // shape). The response is the label array, so re-fetch the PR to
        // honor the verb's updated-PR return.
        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}" +
                   $"/issues/{Encode(request.PrNumber)}/labels";
        var result = await _http
            .PostJsonAsync<List<GitHubLabelDto>>(path, new { labels = request.Labels }, ct)
            .ConfigureAwait(false);
        return result switch
        {
            PlatformResult<List<GitHubLabelDto>>.Ok => await GetPullRequestAsync(
                request.Owner, request.RepoName, request.PrNumber, ct).ConfigureAwait(false),
            PlatformResult<List<GitHubLabelDto>>.Failed failed =>
                PlatformResult<PullRequest>.FromError(failed.Error),
            PlatformResult<List<GitHubLabelDto>>.ServiceUnavailable =>
                PlatformResult<PullRequest>.FromServiceUnavailable(),
            _ => throw new InvalidOperationException("unhandled result variant"),
        };
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> RemovePullRequestLabelAsync(
        string owner, string repoName, string prNumber, string label, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}" +
                   $"/issues/{Encode(prNumber)}/labels/{Encode(label)}";
        var result = await _http.DeleteJsonAsync<List<GitHubLabelDto>>(path, ct).ConfigureAwait(false);
        // 404 = label was not present — idempotent success (the live
        // RemoveIssueLabelAsync posture).
        if (result is PlatformResult<List<GitHubLabelDto>>.Failed f
            && f.Error is not PlatformError.NotFound)
        {
            return PlatformResult<PullRequest>.FromError(f.Error);
        }
        if (result is PlatformResult<List<GitHubLabelDto>>.ServiceUnavailable)
        {
            return PlatformResult<PullRequest>.FromServiceUnavailable();
        }
        return await GetPullRequestAsync(owner, repoName, prNumber, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<PullRequest>> SetDraftAsync(
        SetPullRequestDraftRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // GitHub REST cannot toggle draft — the GraphQL mutations
        // convertPullRequestToDraft / markPullRequestReadyForReview are
        // the only path (absorbed from GitHubIntegrationService.cs
        // ~661-709). 1) resolve the PR node_id via REST; 2) run the
        // mutation on the GHES-aware GraphQL endpoint; 3) re-fetch the
        // PR so callers get the full updated record.
        var prResult = await _http
            .GetJsonAsync<GitHubPullRequestDto>(
                PullPath(request.Owner, request.RepoName, request.PrNumber), ct)
            .ConfigureAwait(false);
        if (prResult is not PlatformResult<GitHubPullRequestDto>.Ok prOk)
        {
            return prResult.Map(MapPullRequest);
        }
        var nodeId = prOk.Value.NodeId;
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return PlatformResult<PullRequest>.FromError(
                new PlatformError.InvalidRequest(
                    "invalid_request",
                    $"could not resolve node_id for PR #{request.PrNumber}"));
        }

        var mutation = request.Draft
            ? "mutation($pullRequestId: ID!) { convertPullRequestToDraft(input: { pullRequestId: $pullRequestId }) { pullRequest { isDraft state number } } }"
            : "mutation($pullRequestId: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $pullRequestId }) { pullRequest { isDraft state number } } }";
        var gql = await _http
            .PostGraphQlAsync(mutation, new { pullRequestId = nodeId }, ct)
            .ConfigureAwait(false);
        if (gql is PlatformResult<System.Text.Json.JsonElement>.Failed gqlFailed)
        {
            return PlatformResult<PullRequest>.FromError(gqlFailed.Error);
        }
        if (gql is PlatformResult<System.Text.Json.JsonElement>.ServiceUnavailable)
        {
            return PlatformResult<PullRequest>.FromServiceUnavailable();
        }

        return await GetPullRequestAsync(
            request.Owner, request.RepoName, request.PrNumber, ct).ConfigureAwait(false);
    }

    // ================================================================
    // Epic 31 P1 — the loop verbs (issue lifecycle, releases,
    // review-comment listing, commit reads), absorbed from the live
    // CloseGitHubIssueAsync / AddIssueLabelsAsync / RemoveIssueLabelAsync /
    // CreateGitHubReleaseAsync / GetPullRequestReviewCommentsAsync /
    // GetGitHubCommitsAsync / GetGitHubFileChangesAsync.
    // ================================================================

    /// <inheritdoc />
    public async Task<PlatformResult<Issue>> CloseIssueAsync(
        string owner, string repoName, string issueNumber, string? comment = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);

        // Optional closing comment first — best-effort like the live
        // path (a failed comment must not block the close).
        if (!string.IsNullOrEmpty(comment))
        {
            var commentResult = await _http
                .PostJsonAsync<GitHubCommentDto>(
                    $"{IssuePath(owner, repoName, issueNumber)}/comments",
                    new { body = comment }, ct)
                .ConfigureAwait(false);
            if (commentResult is not PlatformResult<GitHubCommentDto>.Ok)
            {
                _logger.LogWarning(
                    "Closing comment on issue #{Number} in {Owner}/{Repo} failed (continuing with close)",
                    issueNumber, owner, repoName);
            }
        }

        var result = await _http
            .PatchJsonAsync<GitHubIssueDto>(
                IssuePath(owner, repoName, issueNumber), new { state = "closed" }, ct)
            .ConfigureAwait(false);
        return result.Map(MapIssue);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<string>>> AddIssueLabelsAsync(
        AddIssueLabelsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"{IssuePath(request.Owner, request.RepoName, request.IssueNumber)}/labels";
        var result = await _http
            .PostJsonAsync<List<GitHubLabelDto>>(path, new { labels = request.Labels }, ct)
            .ConfigureAwait(false);
        return result.Map(MapLabelNames);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<string>>> RemoveIssueLabelAsync(
        string owner, string repoName, string issueNumber, string label,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var path = $"{IssuePath(owner, repoName, issueNumber)}/labels/{Encode(label)}";
        var result = await _http.DeleteJsonAsync<List<GitHubLabelDto>>(path, ct).ConfigureAwait(false);
        if (result is PlatformResult<List<GitHubLabelDto>>.Failed f
            && f.Error is PlatformError.NotFound)
        {
            // Removing an absent label is idempotent success (interface
            // contract + the live path's 404-tolerant posture). Return
            // the issue's current label set.
            var current = await _http
                .GetJsonAsync<List<GitHubLabelDto>>(
                    $"{IssuePath(owner, repoName, issueNumber)}/labels?per_page={PageSize}", ct)
                .ConfigureAwait(false);
            return current.Map(MapLabelNames);
        }
        return result.Map(MapLabelNames);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Release>> CreateReleaseAsync(
        CreateReleaseRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TagName))
        {
            return PlatformResult<Release>.FromError(
                new PlatformError.InvalidRequest(
                    "invalid_request", "a non-empty release tag is required"));
        }

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/releases";
        // target_commitish only when supplied — GitHub defaults it to
        // the repo's default branch and ignores it when the tag already
        // exists (the absorbed live-path comment).
        var body = new Dictionary<string, object?>
        {
            ["tag_name"] = request.TagName,
            ["name"] = string.IsNullOrWhiteSpace(request.Name) ? request.TagName : request.Name,
            ["body"] = request.Body ?? string.Empty,
            ["draft"] = request.Draft,
            ["prerelease"] = request.Prerelease,
        };
        if (!string.IsNullOrWhiteSpace(request.TargetCommitish))
        {
            body["target_commitish"] = request.TargetCommitish;
        }

        var result = await _http.PostJsonAsync<GitHubReleaseDto>(path, body, ct).ConfigureAwait(false);
        return result.Map(dto => new Release(
            Id: dto.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TagName: dto.TagName ?? request.TagName,
            Name: dto.Name ?? request.TagName,
            HtmlUrl: dto.HtmlUrl ?? string.Empty,
            Draft: dto.Draft,
            Prerelease: dto.Prerelease));
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Release>> GetLatestReleaseAsync(
        string owner, string repoName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        // GitHub's "latest" skips drafts and pre-releases; 404 when the repo has none.
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/releases/latest";
        var result = await _http.GetJsonAsync<GitHubReleaseDto>(path, ct).ConfigureAwait(false);
        return result.Map(dto => new Release(
            Id: dto.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TagName: dto.TagName ?? string.Empty,
            Name: dto.Name ?? dto.TagName ?? string.Empty,
            HtmlUrl: dto.HtmlUrl ?? string.Empty,
            Draft: dto.Draft,
            Prerelease: dto.Prerelease,
            PublishedAt: dto.PublishedAt));
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PullRequestReviewComment>>> ListPullRequestReviewCommentsAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);

        var aggregate = new List<PullRequestReviewComment>();
        var page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = $"{PullPath(owner, repoName, prNumber)}/comments?per_page={PageSize}&page={page}";
            var result = await _http.GetJsonAsync<List<GitHubCommentDto>>(path, ct).ConfigureAwait(false);
            switch (result)
            {
                case PlatformResult<List<GitHubCommentDto>>.Ok ok:
                    foreach (var c in ok.Value)
                    {
                        aggregate.Add(new PullRequestReviewComment(
                            Id: c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            Body: c.Body ?? string.Empty,
                            AuthorLogin: c.User?.Login ?? "unknown",
                            CreatedAt: c.CreatedAt,
                            Path: c.Path,
                            Line: c.Line));
                    }
                    if (ok.Value.Count < PageSize)
                    {
                        return PlatformResult<IReadOnlyList<PullRequestReviewComment>>.FromOk(aggregate);
                    }
                    page++;
                    break;
                case PlatformResult<List<GitHubCommentDto>>.Failed failed:
                    return PlatformResult<IReadOnlyList<PullRequestReviewComment>>.FromError(failed.Error);
                case PlatformResult<List<GitHubCommentDto>>.ServiceUnavailable:
                    return PlatformResult<IReadOnlyList<PullRequestReviewComment>>.FromServiceUnavailable();
                default:
                    throw new InvalidOperationException("unhandled result variant");
            }
        }
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<Commit>>> ListCommitsAsync(
        ListCommitsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}" +
                   $"/commits?sha={Encode(request.Ref)}&per_page={CommitPageSize}";
        if (request.Since is { } since)
        {
            path += $"&since={Encode(since.UtcDateTime.ToString("O"))}";
        }
        var result = await _http.GetJsonAsync<List<GitHubCommitDto>>(path, ct).ConfigureAwait(false);
        return result.Map(list =>
        {
            IReadOnlyList<Commit> commits = list
                .Select(c => new Commit(
                    Sha: c.Sha ?? string.Empty,
                    Message: c.Commit?.Message ?? string.Empty,
                    AuthorName: c.Commit?.Author?.Name ?? string.Empty,
                    Timestamp: c.Commit?.Author?.Date ?? default))
                .ToList();
            return commits;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PrFile>>> ListBranchFileChangesAsync(
        ListBranchFileChangesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Resolve the base ref: explicit, else the repo's default
        // branch (the interface contract; supersedes the live path's
        // main-then-master guess, which broke on repos with any other
        // default branch).
        var baseRef = request.BaseRef;
        if (string.IsNullOrWhiteSpace(baseRef))
        {
            var repoResult = await GetRepoAsync(request.Owner, request.RepoName, ct)
                .ConfigureAwait(false);
            switch (repoResult)
            {
                case PlatformResult<Repo>.Ok repoOk:
                    baseRef = repoOk.Value.DefaultBranch;
                    break;
                case PlatformResult<Repo>.Failed repoFailed:
                    return PlatformResult<IReadOnlyList<PrFile>>.FromError(repoFailed.Error);
                default:
                    return PlatformResult<IReadOnlyList<PrFile>>.FromServiceUnavailable();
            }
        }

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}" +
                   $"/compare/{Encode(baseRef)}...{Encode(request.Branch)}";
        var result = await _http.GetJsonAsync<GitHubCompareDto>(path, ct).ConfigureAwait(false);
        return result.Map(dto =>
        {
            IReadOnlyList<PrFile> files = (dto.Files ?? [])
                .Select(MapPrFile)
                .ToList();
            return files;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PullRequest>>> ListPullRequestsForBranchAsync(
        string owner, string repoName, string sourceBranch, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBranch);

        // One page is enough: a Tamma branch carries one PR, rarely a few.
        var headFilter = $"{owner}:{sourceBranch}";
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/pulls" +
                   $"?state=all&head={Encode(headFilter)}&sort=updated&direction=desc&per_page=100";
        var result = await _http
            .GetJsonAsync<List<GitHubPullRequestDto>>(path, ct)
            .ConfigureAwait(false);
        return result.Map(list =>
        {
            IReadOnlyList<PullRequest> prs = list.Select(MapPullRequest).ToList();
            return prs;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<Commit>>> ListBranchOnlyCommitsAsync(
        string owner, string repoName, string branch, string baseRef, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseRef);

        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}" +
                   $"/compare/{Encode(baseRef)}...{Encode(branch)}";
        var result = await _http.GetJsonAsync<GitHubCompareDto>(path, ct).ConfigureAwait(false);
        // The compare response lists at most 250 commits. A cut or missing list is not the whole
        // branch, so it is reported as an error and the caller keeps the branch.
        if (result is PlatformResult<GitHubCompareDto>.Ok cmp
            && (cmp.Value.Commits is null || cmp.Value.TotalCommits is not { } total || total != cmp.Value.Commits.Count))
        {
            return PlatformResult<IReadOnlyList<Commit>>.FromError(new PlatformError.InvalidRequest(
                "commit_list_incomplete", "the compare response did not list every commit on the branch"));
        }
        return result.Map(dto =>
        {
            IReadOnlyList<Commit> commits = (dto.Commits ?? [])
                .Select(c => new Commit(
                    Sha: c.Sha ?? string.Empty,
                    Message: c.Commit?.Message ?? string.Empty,
                    AuthorName: c.Commit?.Author?.Name ?? string.Empty,
                    Timestamp: c.Commit?.Author?.Date ?? default))
                .ToList();
            return commits;
        });
    }

    // ================================================================
    // Epic 31 P3 (seam 5) — the engine-callback verbs: issue listing,
    // issue creation, security-alert reads. Absorbed from
    // OctokitGitHubEngineCallbackService (Octokit dropped — plain REST
    // over GitHubHttpClient, same layering as everything above).
    // ================================================================

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<Issue>>> ListIssuesAsync(
        ListIssuesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var perPage = Math.Clamp(request.PerPage, 1, 100);
        var page = Math.Max(1, request.Page);
        var state = request.State?.ToLowerInvariant() switch
        {
            "closed" => "closed",
            "all" => "all",
            _ => "open",
        };
        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}" +
                   $"/issues?state={state}&per_page={perPage}&page={page}";
        if (request.Labels is { Count: > 0 } labels)
        {
            path += $"&labels={Encode(string.Join(",", labels))}";
        }

        var result = await _http.GetJsonAsync<List<GitHubIssueDto>>(path, ct).ConfigureAwait(false);
        return result.Map(list =>
        {
            // GitHub's issues endpoint returns PRs too — a row with a
            // pull_request stanza is a PR, not an issue (the absorbed
            // Octokit filter).
            IReadOnlyList<Issue> issues = list
                .Where(i => i.PullRequest is null)
                .Select(MapIssue)
                .ToList();
            return issues;
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Issue>> CreateIssueAsync(
        Tamma.Platforms.Abstractions.Models.CreateIssueRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);

        var body = new
        {
            title = request.Title,
            body = Tamma.Platforms.Abstractions.Models.IssueLinks.BodyFor(request),
            labels = request.Labels ?? (IReadOnlyList<string>)[],
            assignees = request.Assignees ?? (IReadOnlyList<string>)[],
        };
        var result = await _http
            .PostJsonAsync<GitHubIssueDto>(
                $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/issues", body, ct)
            .ConfigureAwait(false);
        return result.Map(MapIssue);
    }

    /// <inheritdoc />
    public async Task<bool> AllBranchCommitsVerifiedAsync(
        string owner, string repoName, string baseSha, string headSha,
        Func<string?, bool> isTrustedAuthor, CancellationToken ct = default)
    {
        var path = $"/repos/{Encode(owner)}/{Encode(repoName)}/compare/{Encode(baseSha)}...{Encode(headSha)}?per_page=100";
        var result = await _http.GetJsonAsync<GitHubCompareDto>(path, ct).ConfigureAwait(false);
        // If the complete comparison does not fit in this response, use the merge fallback.
        return result is PlatformResult<GitHubCompareDto>.Ok { Value: var comparison }
            && comparison.Commits is { Count: > 0 } commits
            && commits.Count == comparison.TotalCommits
            && commits.Any(c => string.Equals(c.Sha, headSha, StringComparison.OrdinalIgnoreCase))
            && commits.All(c => c.Commit?.Verification?.Verified == true
                && isTrustedAuthor(c.Author?.Login)
                && isTrustedAuthor(c.Committer?.Login));
    }

    /// <inheritdoc />
    /// <remarks>Merge: REST <c>PUT /pulls/{n}/update-branch</c>, answered 202; GitHub writes
    /// the merge commit shortly after. Rebase: the GraphQL <c>updatePullRequestBranch</c>
    /// mutation with <c>updateMethod: REBASE</c> (REST has no rebase). A conflict is mapped
    /// to the <c>merge_conflict</c> code so callers do not have to read GitHub's wording.</remarks>
    public async Task<PlatformResult<bool>> UpdateBranchFromBaseAsync(
        string owner, string repoName, string prNumber, string? expectedHeadSha = null,
        bool rebase = false, CancellationToken ct = default)
    {
        PlatformResult<bool> result;
        if (!rebase)
        {
            var body = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(expectedHeadSha))
            {
                body["expected_head_sha"] = expectedHeadSha.Trim();
            }
            result = await _http
                .SendNoContentAsync(HttpMethod.Put, $"{PullPath(owner, repoName, prNumber)}/update-branch", body, ct)
                .ConfigureAwait(false);
        }
        else
        {
            var pr = await _http
                .GetJsonAsync<GitHubPullRequestDto>(PullPath(owner, repoName, prNumber), ct)
                .ConfigureAwait(false);
            if (pr is not PlatformResult<GitHubPullRequestDto>.Ok prOk)
            {
                return pr.Map(_ => false);
            }
            if (string.IsNullOrWhiteSpace(expectedHeadSha)
                || !string.Equals(prOk.Value.Head?.Sha, expectedHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                return PlatformResult<bool>.FromError(new PlatformError.InvalidRequest(
                    "head_moved", $"PR #{prNumber} is not at the verified head"));
            }
            if (string.IsNullOrWhiteSpace(prOk.Value.NodeId))
            {
                return PlatformResult<bool>.FromError(new PlatformError.InvalidRequest(
                    "invalid_request", $"could not resolve node_id for PR #{prNumber}"));
            }
            const string mutation =
                "mutation($pullRequestId: ID!, $expectedHeadOid: GitObjectID) { updatePullRequestBranch(input: { pullRequestId: $pullRequestId, expectedHeadOid: $expectedHeadOid, updateMethod: REBASE }) { pullRequest { number } } }";
            var gql = await _http
                .PostGraphQlAsync(mutation, new
                {
                    pullRequestId = prOk.Value.NodeId,
                    expectedHeadOid = string.IsNullOrWhiteSpace(expectedHeadSha) ? null : expectedHeadSha.Trim(),
                }, ct)
                .ConfigureAwait(false);
            result = gql.Map(_ => true);
        }

        return result is PlatformResult<bool>.Failed { Error: PlatformError.InvalidRequest invalid }
            && invalid.Code is "validation_failed" or "graphql_errors"
            && (invalid.Hint ?? "").Contains("conflict", StringComparison.OrdinalIgnoreCase)
            ? PlatformResult<bool>.FromError(new PlatformError.InvalidRequest("merge_conflict", invalid.Hint))
            : result;
    }

    /// <inheritdoc />
    public async Task<PlatformResult<SecurityAlerts>> ListSecurityAlertsAsync(
        string owner, string repoName, string alertType, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        var wantDependabot = alertType is "dependabot" or "all";
        var wantCodeScanning = alertType is "codeql" or "codeScanning" or "all";

        var dependabot = wantDependabot
            ? await FetchAlertsAsync($"/repos/{Encode(owner)}/{Encode(repoName)}/dependabot/alerts?state=open&per_page=100", ct)
                .ConfigureAwait(false)
            : [];
        var codeScanning = wantCodeScanning
            ? await FetchAlertsAsync($"/repos/{Encode(owner)}/{Encode(repoName)}/code-scanning/alerts?state=open&per_page=100", ct)
                .ConfigureAwait(false)
            : [];

        return PlatformResult<SecurityAlerts>.FromOk(new SecurityAlerts(dependabot, codeScanning));
    }

    /// <summary>Per-scanner fetch — a repo with the scanner disabled (403/404)
    /// contributes an EMPTY list rather than failing the read (the absorbed
    /// per-scanner tolerance).</summary>
    private async Task<IReadOnlyList<string>> FetchAlertsAsync(string path, CancellationToken ct)
    {
        var result = await _http
            .GetJsonAsync<List<System.Text.Json.JsonElement>>(path, ct)
            .ConfigureAwait(false);
        if (result is PlatformResult<List<System.Text.Json.JsonElement>>.Ok ok)
        {
            return ok.Value.Select(e => e.GetRawText()).ToList();
        }
        _logger.LogWarning(
            "Security-alert read failed for {Path} — scanner disabled or inaccessible; returning empty for that scanner",
            path);
        return [];
    }

    // ================================================================
    // Comments / webhooks / repo listing
    // ================================================================

    /// <inheritdoc />
    public async Task<PlatformResult<IssueComment>> CreateIssueCommentAsync(
        string owner, string repoName, string issueOrPrNumber, string body,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(issueOrPrNumber);
        ArgumentNullException.ThrowIfNull(body);

        var path = $"{IssuePath(owner, repoName, issueOrPrNumber)}/comments";
        var result = await _http
            .PostJsonAsync<GitHubCommentDto>(path, new { body }, ct)
            .ConfigureAwait(false);
        return result.Map(MapIssueComment);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<IssueComment>>> ListIssueCommentsAsync(
        string owner, string repoName, string issueNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);
        const int perPage = 100;
        var all = new List<IssueComment>();
        for (var page = 1; page <= IGitPlatformClient.MaxIssueCommentPages; page++)
        {
            var result = await _http
                .GetJsonAsync<List<GitHubCommentDto>>(
                    $"{IssuePath(owner, repoName, issueNumber)}/comments?per_page={perPage}&page={page}", ct)
                .ConfigureAwait(false);
            if (result is not PlatformResult<List<GitHubCommentDto>>.Ok ok)
                return result.Map(_ => (IReadOnlyList<IssueComment>)all);
            all.AddRange(ok.Value.Select(MapIssueComment));
            if (ok.Value.Count < perPage) return PlatformResult<IReadOnlyList<IssueComment>>.FromOk(all);
        }
        return PlatformResult<IReadOnlyList<IssueComment>>.FromError(new PlatformError.InvalidRequest(
            "too_many_comments", $"the issue has more than {IGitPlatformClient.MaxIssueCommentPages * perPage} comments"));
    }

    /// <inheritdoc />
    public async Task<PlatformResult<Issue>> GetIssueAsync(
        string owner, string repoName, string issueNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);
        var result = await _http
            .GetJsonAsync<GitHubIssueDto>(IssuePath(owner, repoName, issueNumber), ct)
            .ConfigureAwait(false);
        // GitHub's issue endpoint also answers for a pull request number; that is not an issue.
        if (result is PlatformResult<GitHubIssueDto>.Ok { Value.PullRequest: not null })
            return PlatformResult<Issue>.FromError(new PlatformError.NotFound());
        return result.Map(MapIssue);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<string>> GetIssueAuthorAsync(
        string owner, string repoName, string issueNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);
        var result = await _http
            .GetJsonAsync<GitHubIssueDto>(IssuePath(owner, repoName, issueNumber), ct)
            .ConfigureAwait(false);
        return result.Map(i => i.User?.Login ?? string.Empty);
    }

    /// <inheritdoc />
    /// <remarks>A GitHub App installation token cannot read <c>/user</c>; that answer is a
    /// failure and the caller relies on the <c>[bot]</c> login check instead.</remarks>
    public async Task<PlatformResult<string>> GetAuthenticatedLoginAsync(CancellationToken ct = default)
    {
        // A GitHub App posts as its own {slug}[bot] account, and its installation token cannot
        // read /user. Callers exclude every [bot] login, which covers the App; no request.
        if (_appMode)
            return PlatformResult<string>.FromError(new PlatformError.InvalidRequest(
                "app_installation", "a GitHub App acts as its {slug}[bot] account; excluded by the [bot] rule"));
        var result = await _http.GetJsonAsync<GitHubOwnerDto>("/user", ct).ConfigureAwait(false);
        return result.Map(u => u.Login ?? string.Empty);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<RepoPermission>> GetRepoPermissionAsync(
        string owner, string repoName, string userLogin, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userLogin);
        var result = await _http
            .GetJsonAsync<GitHubPermissionDto>(
                $"/repos/{Encode(owner)}/{Encode(repoName)}/collaborators/{Encode(userLogin)}/permission", ct)
            .ConfigureAwait(false);
        return result.Map(p => MapPermission(p.Permission));
    }

    // ================================================================
    // Review threads (pr-review-feedback). GitHub exposes threads, their
    // resolved/outdated flags, in-thread replies and resolve only on GraphQL.
    // ================================================================

    private const string ReviewThreadsQuery =
        "query($owner: String!, $name: String!, $number: Int!, $after: String) { "
        + "repository(owner: $owner, name: $name) { pullRequest(number: $number) { "
        + "reviewThreads(first: 100, after: $after) { pageInfo { hasNextPage endCursor } "
        + "nodes { id isResolved isOutdated path line "
        + "comments(first: 100) { nodes { databaseId body createdAt authorAssociation author { __typename login } } } } } } } }";

    /// <summary>Upper bound on review-thread pages (100 threads each).</summary>
    internal const int MaxReviewThreadPages = 10;

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<ReviewThread>>> ListReviewThreadsAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        if (!int.TryParse(prNumber, out var number) || number <= 0)
            throw new ArgumentException("prNumber must be a positive integer", nameof(prNumber));

        var threads = new List<ReviewThread>();
        string? after = null;
        for (var page = 0; page < MaxReviewThreadPages; page++)
        {
            var gql = await _http
                .PostGraphQlAsync(ReviewThreadsQuery, new { owner, name = repoName, number, after }, ct)
                .ConfigureAwait(false);
            if (gql is not PlatformResult<System.Text.Json.JsonElement>.Ok ok)
                return gql.Map(_ => (IReadOnlyList<ReviewThread>)threads);

            if (!ok.Value.TryGetProperty("repository", out var repoEl) || repoEl.ValueKind != System.Text.Json.JsonValueKind.Object
                || !repoEl.TryGetProperty("pullRequest", out var prEl) || prEl.ValueKind != System.Text.Json.JsonValueKind.Object)
                return PlatformResult<IReadOnlyList<ReviewThread>>.FromError(
                    new PlatformError.NotFound());

            var conn = prEl.GetProperty("reviewThreads");
            foreach (var node in conn.GetProperty("nodes").EnumerateArray())
                threads.Add(MapReviewThread(node));

            var pageInfo = conn.GetProperty("pageInfo");
            if (!pageInfo.GetProperty("hasNextPage").GetBoolean())
                return PlatformResult<IReadOnlyList<ReviewThread>>.FromOk(threads);
            after = pageInfo.GetProperty("endCursor").GetString();
        }
        return PlatformResult<IReadOnlyList<ReviewThread>>.FromError(new PlatformError.InvalidRequest(
            "too_many_threads", $"the pull request has more than {MaxReviewThreadPages * 100} review threads"));
    }

    internal static ReviewThread MapReviewThread(System.Text.Json.JsonElement node)
    {
        static string? Str(System.Text.Json.JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String ? p.GetString() : null;

        var comments = new List<ReviewThreadComment>();
        if (node.TryGetProperty("comments", out var c) && c.TryGetProperty("nodes", out var cn))
        {
            foreach (var comment in cn.EnumerateArray())
            {
                var author = comment.TryGetProperty("author", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object ? a : default;
                var isBot = author.ValueKind == System.Text.Json.JsonValueKind.Object
                    && string.Equals(Str(author, "__typename"), "Bot", StringComparison.Ordinal);
                var login = author.ValueKind == System.Text.Json.JsonValueKind.Object ? Str(author, "login") ?? "ghost" : "ghost";
                // GraphQL reports bot logins without the REST "[bot]" suffix; add it so every
                // caller's "[bot]" rule sees the same login on both APIs.
                if (isBot && !login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)) login += "[bot]";
                var id = comment.TryGetProperty("databaseId", out var dbId) && dbId.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? dbId.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : string.Empty;
                comments.Add(new ReviewThreadComment(
                    Id: id,
                    Body: Str(comment, "body") ?? string.Empty,
                    AuthorLogin: login,
                    AuthorIsBot: isBot,
                    AuthorAssociation: Str(comment, "authorAssociation"),
                    CreatedAt: DateTimeOffset.TryParse(Str(comment, "createdAt"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue));
            }
        }

        return new ReviewThread(
            Id: Str(node, "id") ?? string.Empty,
            IsResolved: node.TryGetProperty("isResolved", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.True,
            IsOutdated: node.TryGetProperty("isOutdated", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True,
            Path: Str(node, "path"),
            Line: node.TryGetProperty("line", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Number ? l.GetInt32() : null,
            Comments: comments);
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IssueComment>> ReplyToReviewThreadAsync(
        string owner, string repoName, string prNumber, string threadId, string body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        const string mutation =
            "mutation($threadId: ID!, $body: String!) { addPullRequestReviewThreadReply(input: { pullRequestReviewThreadId: $threadId, body: $body }) "
            + "{ comment { databaseId body createdAt author { login } } } }";
        var gql = await _http.PostGraphQlAsync(mutation, new { threadId, body }, ct).ConfigureAwait(false);
        return gql.Map(data =>
        {
            var comment = data.GetProperty("addPullRequestReviewThreadReply").GetProperty("comment");
            var id = comment.TryGetProperty("databaseId", out var dbId) && dbId.ValueKind == System.Text.Json.JsonValueKind.Number
                ? dbId.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;
            var login = comment.TryGetProperty("author", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object
                && a.TryGetProperty("login", out var lg) ? lg.GetString() ?? "unknown" : "unknown";
            return new IssueComment(id, body, login, DateTimeOffset.UtcNow);
        });
    }

    /// <inheritdoc />
    public async Task<PlatformResult<bool>> ResolveReviewThreadAsync(
        string owner, string repoName, string prNumber, string threadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        const string mutation =
            "mutation($threadId: ID!) { resolveReviewThread(input: { threadId: $threadId }) { thread { id isResolved } } }";
        var gql = await _http.PostGraphQlAsync(mutation, new { threadId }, ct).ConfigureAwait(false);
        return gql.Map(data =>
            data.GetProperty("resolveReviewThread").GetProperty("thread").GetProperty("isResolved").GetBoolean());
    }

    /// <inheritdoc />
    public async Task<PlatformResult<IReadOnlyList<PullRequestReview>>> ListPullRequestReviewsAsync(
        string owner, string repoName, string prNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prNumber);
        var all = new List<PullRequestReview>();
        for (var page = 1; page <= MaxReviewThreadPages; page++)
        {
            var result = await _http
                .GetJsonAsync<List<GitHubReviewDto>>(
                    $"{PullPath(owner, repoName, prNumber)}/reviews?per_page={PageSize}&page={page}", ct)
                .ConfigureAwait(false);
            if (result is not PlatformResult<List<GitHubReviewDto>>.Ok ok)
                return result.Map(_ => (IReadOnlyList<PullRequestReview>)all);
            all.AddRange(ok.Value.Select(r => new PullRequestReview(
                AuthorLogin: r.User?.Login ?? "ghost",
                AuthorIsBot: string.Equals(r.User?.Type, "Bot", StringComparison.OrdinalIgnoreCase)
                    || (r.User?.Login?.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) ?? false),
                State: MapReviewState(r.State),
                SubmittedAt: r.SubmittedAt)));
            if (ok.Value.Count < PageSize) return PlatformResult<IReadOnlyList<PullRequestReview>>.FromOk(all);
        }
        return PlatformResult<IReadOnlyList<PullRequestReview>>.FromOk(all);
    }

    internal static string MapReviewState(string? wire) => wire?.ToUpperInvariant() switch
    {
        "APPROVED" => PullRequestReviewStates.Approved,
        "CHANGES_REQUESTED" => PullRequestReviewStates.ChangesRequested,
        "DISMISSED" => PullRequestReviewStates.Dismissed,
        "PENDING" => PullRequestReviewStates.Pending,
        _ => PullRequestReviewStates.Commented,
    };

    /// <inheritdoc />
    /// <remarks>GitHub issues and PRs share one number space and one
    /// discussion-comment surface (<c>/issues/{n}/comments</c>), so the PR
    /// verb IS the issue verb here — the split exists for GitLab, whose MR
    /// iids are a separate sequence.</remarks>
    public Task<PlatformResult<IssueComment>> CreatePullRequestCommentAsync(
        string owner, string repoName, string prNumber, string body,
        CancellationToken ct = default) =>
        CreateIssueCommentAsync(owner, repoName, prNumber, body, ct);

    /// <inheritdoc />
    public async Task<PlatformResult<WebhookRegistration>> RegisterWebhookAsync(
        RegisterWebhookRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = $"/repos/{Encode(request.Owner)}/{Encode(request.RepoName)}/hooks";
        var body = new
        {
            name = "web",
            active = request.Active,
            events = request.Events,
            config = new
            {
                url = request.DeliveryUrl,
                content_type = "json",
                secret = request.Secret,
            },
        };
        var result = await _http.PostJsonAsync<GitHubHookDto>(path, body, ct).ConfigureAwait(false);
        return result.Map(dto => new WebhookRegistration(
            Id: dto.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Url: dto.Config?.Url ?? request.DeliveryUrl,
            Events: dto.Events ?? new List<string>(request.Events),
            Active: dto.Active));
    }

    /// <inheritdoc />
    /// <remarks>
    /// PAT mode pages <c>GET /user/repos</c>; App mode pages
    /// <c>GET /installation/repositories</c> (the App-token surface —
    /// what <c>OctokitGitHubAppClient.ListInstallationReposAsync</c>
    /// did). Unlike the platform-error verbs, this enumeration THROWS
    /// <see cref="GitHubPlatformApiException"/> on failure — silently
    /// yielding nothing is the vacuous-probe bug (a junk token must
    /// fail onboarding, not connect).
    /// </remarks>
    public async IAsyncEnumerable<Repo> ListAccessibleReposAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var page = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            List<GitHubRepoDto> batch;
            if (_appMode)
            {
                var path = $"/installation/repositories?per_page={PageSize}&page={page}";
                var result = await _http
                    .GetJsonAsync<GitHubInstallationReposDto>(path, ct)
                    .ConfigureAwait(false);
                batch = result switch
                {
                    PlatformResult<GitHubInstallationReposDto>.Ok ok =>
                        ok.Value.Repositories ?? [],
                    PlatformResult<GitHubInstallationReposDto>.Failed failed =>
                        throw new GitHubPlatformApiException(
                            $"GitHub accessible-repos listing failed: {failed.Error.GetType().Name}",
                            failed.Error),
                    _ => throw new GitHubPlatformApiException(
                        "GitHub accessible-repos listing failed: driver could not reach the platform",
                        new PlatformError.ServiceUnavailable()),
                };
            }
            else
            {
                var path = $"/user/repos?per_page={PageSize}&page={page}";
                var result = await _http
                    .GetJsonAsync<List<GitHubRepoDto>>(path, ct)
                    .ConfigureAwait(false);
                batch = result switch
                {
                    PlatformResult<List<GitHubRepoDto>>.Ok ok => ok.Value,
                    PlatformResult<List<GitHubRepoDto>>.Failed failed =>
                        throw new GitHubPlatformApiException(
                            $"GitHub accessible-repos listing failed: {failed.Error.GetType().Name}",
                            failed.Error),
                    _ => throw new GitHubPlatformApiException(
                        "GitHub accessible-repos listing failed: driver could not reach the platform",
                        new PlatformError.ServiceUnavailable()),
                };
            }

            foreach (var dto in batch)
            {
                yield return MapRepo(dto);
            }
            if (batch.Count < PageSize) yield break;
            page++;
        }
    }

    // ================================================================
    // Mapping helpers
    // ================================================================

    private static string PullPath(string owner, string repoName, string prNumber) =>
        $"/repos/{Encode(owner)}/{Encode(repoName)}/pulls/{Encode(prNumber)}";

    private static string IssuePath(string owner, string repoName, string issueNumber) =>
        $"/repos/{Encode(owner)}/{Encode(repoName)}/issues/{Encode(issueNumber)}";

    internal Repo MapRepo(GitHubRepoDto dto)
    {
        var owner = dto.Owner?.Login
            ?? dto.FullName?.Split('/').FirstOrDefault()
            ?? "unknown";
        return new Repo(
            Host: _host,
            Owner: owner,
            Name: dto.Name ?? string.Empty,
            DefaultBranch: dto.DefaultBranch ?? "main",
            IsPrivate: dto.Private,
            Description: dto.Description,
            CloneUrl: dto.CloneUrl ?? string.Empty,
            HtmlUrl: dto.HtmlUrl ?? string.Empty);
    }

    internal static Branch MapBranch(GitHubBranchDto dto) => new(
        Name: dto.Name ?? string.Empty,
        Sha: dto.Commit?.Sha ?? string.Empty,
        Protected: dto.Protected);

    /// <summary>
    /// Epic 31 review — decoding answers TYPED failures instead of silently
    /// coercing "the API told us something else" into Ok(empty bytes):
    /// <list type="bullet">
    ///   <item>non-file types (dir / symlink / submodule) ⇒ <c>not_a_file</c>;</item>
    ///   <item><c>encoding:"none"</c> with a non-zero size — the documented
    ///     1–100 MB answer under the default JSON accept type — ⇒
    ///     <c>file_too_large</c> (a caller that needs such files can re-fetch
    ///     with the raw media type; silently answering byte[0] made callers
    ///     analyze a large file as if it were empty);</item>
    ///   <item>corrupt base64 ⇒ <c>decode_failed</c>;</item>
    ///   <item>a genuinely EMPTY file (size 0 — GitHub also reports it as
    ///     <c>encoding:"none"</c>) ⇒ Ok(byte[0]), the one honest empty.</item>
    /// </list>
    /// </summary>
    internal static PlatformResult<byte[]> DecodeContents(GitHubContentsDto dto)
    {
        if (!string.Equals(dto.Type, "file", StringComparison.OrdinalIgnoreCase))
        {
            return PlatformResult<byte[]>.FromError(new PlatformError.InvalidRequest(
                "not_a_file",
                $"the path is a '{dto.Type ?? "unknown"}', not a file — file-content reads require a file"));
        }

        if (string.Equals(dto.Encoding, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (dto.Size == 0)
            {
                return PlatformResult<byte[]>.FromOk(Array.Empty<byte>());
            }
            return PlatformResult<byte[]>.FromError(new PlatformError.InvalidRequest(
                "file_too_large",
                $"GitHub omits inline content for files between 1 MB and 100 MB under the JSON "
                + $"media type (size={dto.Size} bytes); re-fetch with the raw media type to read it"));
        }

        if (string.Equals(dto.Encoding, "base64", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(dto.Content))
        {
            try
            {
                // GitHub base64 bodies carry embedded newlines.
                return PlatformResult<byte[]>.FromOk(
                    Convert.FromBase64String(dto.Content.Replace("\n", string.Empty)));
            }
            catch (FormatException ex)
            {
                return PlatformResult<byte[]>.FromError(new PlatformError.InvalidRequest(
                    "decode_failed",
                    $"the file's base64 content could not be decoded: {ex.Message}"));
            }
        }

        return PlatformResult<byte[]>.FromOk(string.IsNullOrEmpty(dto.Content)
            ? Array.Empty<byte>()
            : Encoding.UTF8.GetBytes(dto.Content));
    }

    internal static PullRequest MapPullRequest(GitHubPullRequestDto dto)
    {
        var merged = dto.Merged || dto.MergedAt is not null;
        var state = (dto.State?.ToLowerInvariant(), merged) switch
        {
            (_, true) => PullRequestState.Merged,
            ("closed", _) => PullRequestState.Closed,
            _ => PullRequestState.Open,
        };
        return new PullRequest(
            Number: dto.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Title: dto.Title ?? string.Empty,
            Body: dto.Body,
            SourceBranch: dto.Head?.Ref ?? string.Empty,
            TargetBranch: dto.Base?.Ref ?? string.Empty,
            State: state,
            IsDraft: dto.Draft,
            HtmlUrl: dto.HtmlUrl ?? string.Empty,
            AuthorLogin: dto.User?.Login ?? "unknown",
            CreatedAt: dto.CreatedAt,
            UpdatedAt: dto.UpdatedAt)
        {
            // Epic 31 P2 — merge read-backs consumed by the retyped
            // merge core (idempotency + confirmed-conflict gate).
            MergeCommitSha = dto.MergeCommitSha,
            Mergeable = dto.Mergeable,
            MergeableState = dto.MergeableState,
            HeadSha = dto.Head?.Sha,
            BaseSha = dto.Base?.Sha,
            SourceRepository = dto.Head?.Repo?.FullName,
            ClosedAt = dto.ClosedAt ?? dto.MergedAt,
        };
    }

    internal static PrFile MapPrFile(GitHubPrFileDto dto)
    {
        var status = dto.Status?.ToLowerInvariant() switch
        {
            "added" => PrFileStatus.Added,
            "modified" => PrFileStatus.Modified,
            "removed" => PrFileStatus.Removed,
            "renamed" => PrFileStatus.Renamed,
            "copied" => PrFileStatus.Copied,
            _ => PrFileStatus.Other,
        };
        return new PrFile(
            Path: dto.Filename ?? string.Empty,
            Status: status,
            Additions: dto.Additions,
            Deletions: dto.Deletions,
            Patch: dto.Patch);
    }

    internal static IssueComment MapIssueComment(GitHubCommentDto dto) => new(
        Id: dto.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Body: dto.Body ?? string.Empty,
        AuthorLogin: dto.User?.Login ?? "unknown",
        CreatedAt: dto.CreatedAt,
        AuthorAssociation: dto.AuthorAssociation,
        AuthorIsBot: string.Equals(dto.User?.Type, "Bot", StringComparison.OrdinalIgnoreCase)
            || (dto.User?.Login?.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) ?? false));

    /// <summary>GitHub's collaborator permission wire, coarsened.</summary>
    internal static RepoPermission MapPermission(string? wire) => wire?.ToLowerInvariant() switch
    {
        "admin" => RepoPermission.Admin,
        "maintain" or "write" => RepoPermission.Write,
        "triage" or "read" => RepoPermission.Read,
        _ => RepoPermission.None,
    };

    internal static Issue MapIssue(GitHubIssueDto dto) => new(
        Number: dto.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Title: dto.Title ?? string.Empty,
        Body: dto.Body,
        State: string.Equals(dto.State, "closed", StringComparison.OrdinalIgnoreCase)
            ? IssueState.Closed
            : IssueState.Open,
        HtmlUrl: dto.HtmlUrl ?? string.Empty,
        Labels: MapLabelNames(dto.Labels ?? []));

    private static IReadOnlyList<string> MapLabelNames(List<GitHubLabelDto> labels) =>
        labels
            .Select(l => l.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .ToList();

    private static string Encode(string segment) => Uri.EscapeDataString(segment);

    private static string EncodePath(string path)
    {
        // Slashes stay literal in contents paths — escape per segment.
        var parts = path.Split('/', StringSplitOptions.None);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = Uri.EscapeDataString(parts[i]);
        }
        return string.Join('/', parts).TrimStart('/');
    }
}
