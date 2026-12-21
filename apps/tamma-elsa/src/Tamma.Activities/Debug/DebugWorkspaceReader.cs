using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Debug.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Core.Security;

namespace Tamma.Activities.Debug;

/// <summary>
/// Safe, bounded local git history/blame and workspace file reader for the debug
/// context-gathering activities (<see cref="CollectGitHistoryActivity"/> and
/// <see cref="CollectRelevantCodeActivity"/>).
///
/// <para>Security invariants:</para>
/// <list type="bullet">
///   <item>All git commands execute directly via <see cref="ProcessStartInfo.ArgumentList"/>
///     with <c>UseShellExecute = false</c> — ZERO shell string interpolation.</item>
///   <item>Child process environment is stripped via <see cref="ProcessEnvironmentAllowlist"/>
///     so host/API secrets never leak into git subprocesses.</item>
///   <item>Refs are syntax-validated (no leading <c>-</c>, no rev-spec metacharacters) and
///     resolved to a hex commit SHA via <c>git rev-parse --verify --end-of-options</c>
///     before any <c>log</c>/<c>blame</c>/<c>show</c> call. Invalid or missing refs fail closed.</item>
///   <item>Every path argument follows <c>--</c> and must stay inside the canonicalized
///     workspace/repo root after resolving all symlinks (file and intermediate directory links),
///     excluding <c>.git/</c> internals and secret files (<see cref="SecretPaths"/>).</item>
///   <item>Subprocess duration, stdout/stderr sizes, file counts, line counts, and snippet
///     character totals are strictly bounded.</item>
/// </list>
/// </summary>
internal sealed class DebugWorkspaceReader
{
    public const int DefaultMaxCommits = 20;
    public const int RuntimeErrorMaxCommits = 30;
    public const int HardMaxCommits = 50;

    public const int DefaultMaxBlameFiles = 5;
    public const int DefaultMaxBlameLinesPerFile = 50;
    public const int DefaultMaxTotalBlameEntries = 100;

    public const int DefaultMaxFiles = 10;
    public const int DefaultMaxLinesPerFile = 100;
    public const int HardMaxLinesPerFile = 200;
    public const int DefaultMaxLineLength = 2_000;
    public const int DefaultMaxCharsPerSnippet = 16 * 1024;
    public const int DefaultMaxTotalSnippetChars = 64 * 1024;

    public const int DefaultMaxGitStdoutChars = 256 * 1024;
    public const int DefaultMaxGitStderrChars = 32 * 1024;
    public static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(10);

    private static readonly IConfiguration EmptyConfiguration = new ConfigurationBuilder().Build();

    private static readonly Regex LineRangeSuffixRegex = new(
        @"^(?<path>.+):(?<start>\d+)(?:-(?<end>\d+))?$",
        RegexOptions.Compiled);

    private readonly ILogger? _logger;
    private readonly IConfiguration _configuration;
    private readonly string _gitBinary;
    private readonly TimeSpan _gitTimeout;

    public DebugWorkspaceReader(
        ILogger? logger = null,
        IConfiguration? configuration = null,
        TimeSpan? gitTimeout = null)
    {
        _logger = logger;
        _configuration = configuration ?? EmptyConfiguration;
        _gitBinary = string.IsNullOrWhiteSpace(_configuration["ToolExecution:GitBinary"])
            ? "git"
            : _configuration["ToolExecution:GitBinary"]!;
        _gitTimeout = gitTimeout ?? DefaultGitTimeout;
    }

    public sealed record FileSpec(string RawPath, int? StartLine, int? EndLine, int? TargetLine);

    public sealed record ContainedFilePath(
        string CanonicalRoot,
        string CanonicalPath,
        string RelativePath);

    public sealed record ParsedCommit(
        string Sha,
        DateTime TimestampUtc,
        string Author,
        string Message,
        int Additions,
        int Deletions,
        List<string> Files);

    public sealed record GitProcessResult(
        bool Success,
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut,
        bool Truncated);

    /// <summary>
    /// Resolves the local workspace root to inspect, if any.
    /// Never silently falls back to <see cref="Environment.CurrentDirectory"/>.
    /// </summary>
    public static string? ResolveWorkspaceRoot(
        string? explicitWorkspaceRoot,
        string? repositoryUrl,
        IConfiguration? configuration,
        out bool explicitlyLocal)
    {
        if (!string.IsNullOrWhiteSpace(explicitWorkspaceRoot))
        {
            explicitlyLocal = true;
            return explicitWorkspaceRoot.Trim();
        }

        if (IsLocalFilesystemPath(repositoryUrl))
        {
            explicitlyLocal = true;
            return repositoryUrl!.Trim();
        }

        var configured = configuration?["ToolExecution:WorkspaceRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            explicitlyLocal = false;
            return configured.Trim();
        }

        explicitlyLocal = false;
        return null;
    }

    /// <summary>
    /// Returns true only when <paramref name="value"/> is an unambiguous rooted local
    /// filesystem path (never a remote URL or <c>owner/repo</c> slug).
    /// </summary>
    public static bool IsLocalFilesystemPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("git://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Path.IsPathRooted(trimmed);
    }

    /// <summary>
    /// Formats a commit SHA to 7 characters safely without throwing on shorter strings.
    /// </summary>
    public static string ShortSha(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
            return "unknown";
        var trimmed = sha.Trim();
        return trimmed.Length <= 7 ? trimmed : trimmed[..7];
    }

    /// <summary>
    /// Parses a file specification that may include a trailing <c>:line</c> or
    /// <c>:start-end</c> range (e.g. <c>src/Foo.cs:42</c> or <c>src/Foo.cs:10-30</c>).
    /// </summary>
    public static FileSpec ParseFileSpec(string rawSpec)
    {
        var trimmed = (rawSpec ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return new FileSpec(string.Empty, null, null, null);

        var match = LineRangeSuffixRegex.Match(trimmed);
        if (match.Success)
        {
            var pathPart = match.Groups["path"].Value;
            if (int.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                && start > 0)
            {
                if (match.Groups["end"].Success
                    && int.TryParse(match.Groups["end"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var end)
                    && end >= start)
                {
                    return new FileSpec(pathPart, start, end, null);
                }

                return new FileSpec(pathPart, null, null, start);
            }
        }

        return new FileSpec(trimmed, null, null, null);
    }

    /// <summary>
    /// Validates and canonicalizes a file path against <paramref name="workspaceRoot"/>.
    /// Rejects path traversal (<c>..</c>), absolute escapes, symlinks (file or intermediate
    /// directory) escaping the canonical root, <c>.git/</c> internals, and secret files.
    /// </summary>
    public static bool TryResolveContainedFile(
        string workspaceRoot,
        string requestedPath,
        out ContainedFilePath? contained,
        out string? error)
    {
        contained = null;
        error = null;

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            error = "Workspace root does not exist.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            error = "Requested path is empty.";
            return false;
        }

        if (ContainsControlChars(requestedPath))
        {
            error = "Requested path contains invalid control characters.";
            return false;
        }

        try
        {
            var fullRoot = Path.GetFullPath(workspaceRoot);
            var canonicalRoot = PathValidator.ResolveLinks(fullRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!Directory.Exists(canonicalRoot))
            {
                error = "Canonical workspace root does not exist.";
                return false;
            }

            var combinedLogical = Path.IsPathRooted(requestedPath)
                ? Path.GetFullPath(requestedPath)
                : Path.GetFullPath(Path.Combine(canonicalRoot, requestedPath));

            // 1. Logical containment check (catches ../ and absolute paths outside root).
            PathValidator.EnsureWithin(combinedLogical, canonicalRoot);

            // 2. Physical containment check resolving every symlink along the full path
            //    (catches file symlinks, intermediate directory symlinks, and chained links).
            var canonicalTarget = PathValidator.ResolveLinks(combinedLogical)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            PathValidator.EnsureWithin(canonicalTarget, canonicalRoot);

            if (string.Equals(canonicalTarget, canonicalRoot, StringComparison.OrdinalIgnoreCase))
            {
                error = "Requested path resolves to workspace root directory rather than a file.";
                return false;
            }

            var logicalRelative = Path.GetRelativePath(canonicalRoot, combinedLogical).Replace('\\', '/');
            var canonicalRelative = Path.GetRelativePath(canonicalRoot, canonicalTarget).Replace('\\', '/');

            if (IsDisallowedRelativePath(logicalRelative) || IsDisallowedRelativePath(canonicalRelative))
            {
                error = "Requested path is outside workspace root or targets restricted repository internals.";
                return false;
            }

            if (SecretPaths.IsSecret(logicalRelative) || SecretPaths.IsSecret(canonicalRelative))
            {
                error = "Requested path targets a secret file and is refused.";
                return false;
            }

            contained = new ContainedFilePath(canonicalRoot, canonicalTarget, canonicalRelative);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Validates basic git ref syntax to prevent flag injection and rev-spec expressions.
    /// </summary>
    public static bool IsValidGitRefSyntax(string? gitRef)
    {
        if (string.IsNullOrWhiteSpace(gitRef))
            return false;

        var trimmed = gitRef.Trim();
        if (trimmed.Length is 0 or > 256)
            return false;

        // Never allow leading '-' (flag injection).
        if (trimmed[0] == '-')
            return false;

        if (trimmed.StartsWith('/') || trimmed.EndsWith('/') || trimmed.EndsWith('.')
            || trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains("@{", StringComparison.Ordinal)
            || trimmed.Contains("//", StringComparison.Ordinal)
            || trimmed.Contains('\\'))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch <= 0x20 || ch == 0x7f
                || ch is '*' or '?' or '[' or '~' or '^' or ':')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsHexSha(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var s = value.Trim();
        if (s.Length is not (40 or 64))
            return false;

        foreach (var ch in s)
        {
            var isHex = (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Collects real git commits, aggregate diff stats, and bounded <c>git blame</c> lines
    /// from a local git repository. Fails closed on missing repo or invalid/missing ref.
    /// </summary>
    public async Task<GitHistoryContext> CollectGitHistoryAsync(
        string workspaceRoot,
        string? branchName,
        string mode,
        IReadOnlyList<string>? relevantFiles,
        CancellationToken ct)
    {
        var canonicalRoot = TryCanonicalizeExistingDirectory(workspaceRoot);
        if (canonicalRoot is null)
        {
            return FailGitHistory($"Workspace root does not exist: '{workspaceRoot}'");
        }

        var gitRoot = await TryResolveGitRepoRootAsync(canonicalRoot, ct).ConfigureAwait(false);
        if (gitRoot is null)
        {
            return FailGitHistory($"Directory is not a git repository: '{workspaceRoot}'");
        }

        var (sha, refError) = await ResolveCommitShaAsync(gitRoot, branchName, ct).ConfigureAwait(false);
        if (sha is null)
        {
            return FailGitHistory(refError ?? "Invalid or missing git ref");
        }

        var maxCommits = string.Equals(mode, "RuntimeError", StringComparison.OrdinalIgnoreCase)
            ? RuntimeErrorMaxCommits
            : DefaultMaxCommits;
        maxCommits = Math.Clamp(maxCommits, 1, HardMaxCommits);

        var (commits, logError) = await ReadRecentCommitsAsync(gitRoot, sha, maxCommits, ct).ConfigureAwait(false);
        if (logError is not null)
        {
            return FailGitHistory(logError);
        }

        var result = new GitHistoryContext
        {
            RecentCommits = commits
                .Select(c => $"[{ShortSha(c.Sha)}] {c.TimestampUtc:yyyy-MM-dd HH:mm} {c.Author}: {c.Message}")
                .ToList()
        };

        var totalAdditions = commits.Sum(c => c.Additions);
        var totalDeletions = commits.Sum(c => c.Deletions);
        var allFiles = commits
            .SelectMany(c => c.Files)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        result.DiffSummary = commits.Count == 0
            ? "0 commits"
            : $"{commits.Count} commits, +{totalAdditions}/-{totalDeletions} lines, " +
              $"{allFiles.Count} files changed: {string.Join(", ", allFiles.Take(10))}";

        // Candidate files for real git blame: explicit relevantFiles first, then files from commits.
        var blameCandidates = BuildBlameCandidates(relevantFiles, allFiles);
        result.BlameInfo = await CollectBlameAsync(
            canonicalRoot, gitRoot, sha, blameCandidates, ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Runs bounded real <c>git blame</c> for the given candidate files against a local checkout.
    /// Returns an empty list (never fabricated blame) if the checkout or ref is unavailable.
    /// </summary>
    public async Task<List<string>> TryCollectBlameForCheckoutAsync(
        string workspaceRoot,
        string? branchName,
        IReadOnlyList<string> candidateFiles,
        CancellationToken ct)
    {
        if (candidateFiles.Count == 0)
            return new List<string>();

        var canonicalRoot = TryCanonicalizeExistingDirectory(workspaceRoot);
        if (canonicalRoot is null)
            return new List<string>();

        var gitRoot = await TryResolveGitRepoRootAsync(canonicalRoot, ct).ConfigureAwait(false);
        if (gitRoot is null)
            return new List<string>();

        var (sha, _) = await ResolveCommitShaAsync(gitRoot, branchName, ct).ConfigureAwait(false);
        if (sha is null)
            return new List<string>();

        var specs = candidateFiles
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(ParseFileSpec)
            .ToList();

        return await CollectBlameAsync(canonicalRoot, gitRoot, sha, specs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Collects real, bounded code snippets citing <c>file:line</c> from a local workspace.
    /// Refuses path traversal, symlinks escaping root, secret files, and invalid/missing refs.
    /// </summary>
    public async Task<RelevantCode> CollectRelevantCodeAsync(
        string workspaceRoot,
        string? branchName,
        string mode,
        IReadOnlyList<string>? relevantFiles,
        IReadOnlyList<string>? preloadedRecentChanges,
        int maxLinesPerFile,
        CancellationToken ct)
    {
        var result = new RelevantCode();
        if (preloadedRecentChanges is { Count: > 0 })
            result.RecentChanges.AddRange(preloadedRecentChanges);

        var canonicalRoot = TryCanonicalizeExistingDirectory(workspaceRoot);
        if (canonicalRoot is null)
        {
            _logger?.LogWarning("Workspace root does not exist; skipping local code reads");
            return result;
        }

        var clampedMaxLines = Math.Clamp(
            maxLinesPerFile <= 0 ? DefaultMaxLinesPerFile : maxLinesPerFile,
            1,
            HardMaxLinesPerFile);

        var gitRoot = await TryResolveGitRepoRootAsync(canonicalRoot, ct).ConfigureAwait(false);
        string? targetCommitSha = null;
        string? headCommitSha = null;
        var hasExplicitBranch = !string.IsNullOrWhiteSpace(branchName);

        if (hasExplicitBranch)
        {
            if (gitRoot is null)
            {
                _logger?.LogWarning(
                    "Branch '{Branch}' requested but workspace is not a git repository; failing closed",
                    branchName);
                return result;
            }

            var (resolvedSha, refError) = await ResolveCommitShaAsync(gitRoot, branchName, ct).ConfigureAwait(false);
            if (resolvedSha is null)
            {
                _logger?.LogWarning("Invalid or missing git ref '{Branch}': {Error}", branchName, refError);
                return result;
            }

            targetCommitSha = resolvedSha;
            (headCommitSha, _) = await ResolveCommitShaAsync(gitRoot, "HEAD", ct).ConfigureAwait(false);
        }
        else if (gitRoot is not null)
        {
            (headCommitSha, _) = await ResolveCommitShaAsync(gitRoot, "HEAD", ct).ConfigureAwait(false);
            targetCommitSha = headCommitSha;
        }

        // Discover recent file changes from local git history when not already provided by mediation.
        var candidateSpecs = new List<FileSpec>();
        var seenRawPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (relevantFiles is not null)
        {
            foreach (var raw in relevantFiles)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var spec = ParseFileSpec(raw);
                if (spec.RawPath.Length > 0 && seenRawPaths.Add(spec.RawPath))
                    candidateSpecs.Add(spec);
            }
        }

        if (gitRoot is not null && targetCommitSha is not null && result.RecentChanges.Count == 0)
        {
            var perFileChanges = await ReadCommitFileChangesAsync(gitRoot, targetCommitSha, 10, ct)
                .ConfigureAwait(false);
            foreach (var change in perFileChanges)
            {
                var fullCandidate = Path.Combine(gitRoot, change.FilePath);
                if (!TryResolveContainedFile(canonicalRoot, fullCandidate, out var contained, out _))
                    continue;

                result.RecentChanges.Add(
                    $"modified: {contained!.RelativePath} (+{change.Additions}/-{change.Deletions})");

                if (seenRawPaths.Add(contained.RelativePath))
                    candidateSpecs.Add(new FileSpec(contained.RelativePath, null, null, null));
            }
        }

        // For TddFailure mode, prioritize non-test implementation files before test/spec files.
        if (string.Equals(mode, "TddFailure", StringComparison.OrdinalIgnoreCase))
        {
            candidateSpecs = candidateSpecs
                .OrderBy(s => s.RawPath.Contains("test", StringComparison.OrdinalIgnoreCase)
                    || s.RawPath.Contains("spec", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ToList();
        }

        var readFromGitObject = gitRoot is not null
            && targetCommitSha is not null
            && !string.Equals(targetCommitSha, headCommitSha, StringComparison.OrdinalIgnoreCase);

        var totalSnippetChars = 0;
        var addedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in candidateSpecs)
        {
            if (result.Snippets.Count >= DefaultMaxFiles || totalSnippetChars >= DefaultMaxTotalSnippetChars)
                break;

            if (!TryResolveContainedFile(canonicalRoot, spec.RawPath, out var contained, out var containmentError))
            {
                _logger?.LogWarning(
                    "Refusing file path outside workspace containment: '{Path}' ({Reason})",
                    spec.RawPath, containmentError);
                continue;
            }

            var remainingBudget = Math.Min(
                DefaultMaxCharsPerSnippet,
                DefaultMaxTotalSnippetChars - totalSnippetChars);
            if (remainingBudget <= 0)
                break;

            CodeSnippet? snippet;
            if (readFromGitObject)
            {
                var gitRelPath = TryGetGitRelativePath(gitRoot!, contained!.CanonicalPath);
                if (gitRelPath is null)
                    continue;

                snippet = await ReadBoundedGitBlobSnippetAsync(
                    gitRoot!, targetCommitSha!, gitRelPath, contained.RelativePath,
                    spec, clampedMaxLines, remainingBudget, ct).ConfigureAwait(false);
            }
            else
            {
                snippet = await ReadBoundedLocalFileSnippetAsync(
                    contained!.CanonicalPath, contained.RelativePath,
                    spec, clampedMaxLines, remainingBudget, ct).ConfigureAwait(false);
            }

            if (snippet is null)
                continue;

            if (addedRelativePaths.Add(contained!.RelativePath))
                result.FilePaths.Add(contained.RelativePath);

            result.Snippets.Add(snippet);
            totalSnippetChars += snippet.Content.Length;
        }

        return result;
    }

    public async Task<string?> TryResolveGitRepoRootAsync(string canonicalDir, CancellationToken ct)
    {
        var run = await RunGitAsync(
            canonicalDir,
            new[] { "-C", canonicalDir, "-c", "core.pager=cat", "rev-parse", "--show-toplevel" },
            DefaultMaxGitStdoutChars,
            ct).ConfigureAwait(false);

        if (!run.Success || string.IsNullOrWhiteSpace(run.StdOut))
            return null;

        var rawTop = run.StdOut.Trim();
        if (!Directory.Exists(rawTop))
            return null;

        try
        {
            return PathValidator.ResolveLinks(Path.GetFullPath(rawTop))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public async Task<(string? Sha, string? Error)> ResolveCommitShaAsync(
        string gitRoot,
        string? branchOrRef,
        CancellationToken ct)
    {
        var targetRef = string.IsNullOrWhiteSpace(branchOrRef) ? "HEAD" : branchOrRef.Trim();
        if (!IsValidGitRefSyntax(targetRef))
            return (null, $"Invalid git ref syntax: '{targetRef}'");

        var run = await RunGitAsync(
            gitRoot,
            new[]
            {
                "-C", gitRoot,
                "-c", "core.pager=cat",
                "rev-parse",
                "--verify",
                "--end-of-options",
                $"{targetRef}^{{commit}}"
            },
            1024,
            ct).ConfigureAwait(false);

        if (!run.Success)
        {
            var reason = string.IsNullOrWhiteSpace(run.StdErr)
                ? $"Git ref '{targetRef}' could not be resolved"
                : run.StdErr.Trim();
            return (null, reason);
        }

        var sha = run.StdOut.Trim();
        if (!IsHexSha(sha))
            return (null, $"Resolved git ref '{targetRef}' did not yield a valid commit SHA");

        return (sha.ToLowerInvariant(), null);
    }

    private async Task<(List<ParsedCommit> Commits, string? Error)> ReadRecentCommitsAsync(
        string gitRoot,
        string verifiedSha,
        int maxCommits,
        CancellationToken ct)
    {
        var args = new[]
        {
            "-C", gitRoot,
            "-c", "core.pager=cat",
            "-c", "core.quotePath=false",
            "log",
            "--no-color",
            "--no-renames",
            $"--max-count={maxCommits}",
            "--numstat",
            "--format=%x1e%H%x1f%aI%x1f%an%x1f%s",
            verifiedSha,
            "--"
        };

        var run = await RunGitAsync(gitRoot, args, DefaultMaxGitStdoutChars, ct).ConfigureAwait(false);
        if (!run.Success)
        {
            var err = run.TimedOut
                ? "git log timed out"
                : string.IsNullOrWhiteSpace(run.StdErr)
                    ? $"git log failed with exit code {run.ExitCode}"
                    : run.StdErr.Trim();
            return (new List<ParsedCommit>(), err);
        }

        return (ParseGitLogOutput(run.StdOut), null);
    }

    private sealed record LocalFileChangeStat(string FilePath, int Additions, int Deletions);

    private async Task<List<LocalFileChangeStat>> ReadCommitFileChangesAsync(
        string gitRoot,
        string verifiedSha,
        int maxCommits,
        CancellationToken ct)
    {
        var args = new[]
        {
            "-C", gitRoot,
            "-c", "core.pager=cat",
            "-c", "core.quotePath=false",
            "log",
            "--no-color",
            "--no-renames",
            $"--max-count={maxCommits}",
            "--numstat",
            "--format=",
            verifiedSha,
            "--"
        };

        var run = await RunGitAsync(gitRoot, args, DefaultMaxGitStdoutChars, ct).ConfigureAwait(false);
        if (!run.Success || string.IsNullOrWhiteSpace(run.StdOut))
            return new List<LocalFileChangeStat>();

        var order = new List<string>();
        var totals = new Dictionary<string, (int Add, int Del)>(StringComparer.Ordinal);

        foreach (var rawLine in run.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\t');
            if (parts.Length < 3)
                continue;

            var file = parts[2].Trim();
            if (file.Length == 0)
                continue;

            var add = int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : 0;
            var del = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d : 0;

            if (!totals.TryGetValue(file, out var existing))
            {
                order.Add(file);
                totals[file] = (add, del);
            }
            else
            {
                totals[file] = (existing.Add + add, existing.Del + del);
            }
        }

        return order.Select(f => new LocalFileChangeStat(f, totals[f].Add, totals[f].Del)).ToList();
    }

    private async Task<List<string>> CollectBlameAsync(
        string canonicalRoot,
        string gitRoot,
        string verifiedSha,
        IReadOnlyList<FileSpec> candidates,
        CancellationToken ct)
    {
        var blameEntries = new List<string>();
        var blamedFiles = 0;
        var seenCanonicalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in candidates)
        {
            if (blamedFiles >= DefaultMaxBlameFiles || blameEntries.Count >= DefaultMaxTotalBlameEntries)
                break;

            if (!TryResolveContainedFile(canonicalRoot, spec.RawPath, out var contained, out var err))
            {
                _logger?.LogWarning(
                    "Skipping blame for path outside workspace containment: '{Path}' ({Reason})",
                    spec.RawPath, err);
                continue;
            }

            if (!seenCanonicalPaths.Add(contained!.CanonicalPath))
                continue;

            var gitRelPath = TryGetGitRelativePath(gitRoot, contained.CanonicalPath);
            if (gitRelPath is null)
                continue;

            // Verify the target is a regular file blob (mode 100*) at the verified commit
            // rather than a git symlink (120000) or deleted file.
            if (!await IsRegularBlobAtCommitAsync(gitRoot, verifiedSha, gitRelPath, ct).ConfigureAwait(false))
                continue;

            var (startLine, lineCount) = ComputeBlameRange(spec, DefaultMaxBlameLinesPerFile);

            var args = new[]
            {
                "-C", gitRoot,
                "-c", "core.pager=cat",
                "-c", "core.quotePath=false",
                "blame",
                "--porcelain",
                "-L", $"{startLine},+{lineCount}",
                verifiedSha,
                "--",
                gitRelPath
            };

            var run = await RunGitAsync(gitRoot, args, DefaultMaxGitStdoutChars, ct).ConfigureAwait(false);
            if (!run.Success || string.IsNullOrWhiteSpace(run.StdOut))
                continue;

            var remaining = DefaultMaxTotalBlameEntries - blameEntries.Count;
            var parsed = ParseGitBlamePorcelain(run.StdOut, contained.RelativePath, remaining);
            if (parsed.Count > 0)
            {
                blameEntries.AddRange(parsed);
                blamedFiles++;
            }
        }

        return blameEntries;
    }

    private async Task<bool> IsRegularBlobAtCommitAsync(
        string gitRoot,
        string verifiedSha,
        string gitRelativePath,
        CancellationToken ct)
    {
        var run = await RunGitAsync(
            gitRoot,
            new[]
            {
                "-C", gitRoot,
                "-c", "core.pager=cat",
                "-c", "core.quotePath=false",
                "ls-tree",
                verifiedSha,
                "--",
                gitRelativePath
            },
            4096,
            ct).ConfigureAwait(false);

        if (!run.Success || string.IsNullOrWhiteSpace(run.StdOut))
            return false;

        // Format: "<mode> <type> <object>\t<file>" e.g. "100644 blob <sha>\tsrc/Foo.cs"
        // Refuse symlinks ("120000"), submodules ("160000"), and trees ("040000").
        var firstLine = run.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(firstLine))
            return false;

        return (firstLine.StartsWith("100644 blob ", StringComparison.Ordinal)
                || firstLine.StartsWith("100755 blob ", StringComparison.Ordinal));
    }

    private async Task<CodeSnippet?> ReadBoundedLocalFileSnippetAsync(
        string canonicalPath,
        string displayRelativePath,
        FileSpec spec,
        int maxLines,
        int maxChars,
        CancellationToken ct)
    {
        if (!File.Exists(canonicalPath))
            return null;

        var (startLine, endLine) = ComputeSnippetRange(spec, maxLines);

        // Quick binary check on initial bytes before decoding lines.
        if (await LooksBinaryFileAsync(canonicalPath, ct).ConfigureAwait(false))
            return null;

        var sb = new StringBuilder();
        var actualStart = 0;
        var actualEnd = 0;
        var currentLine = 0;

        using var stream = new FileStream(
            canonicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                break;

            currentLine++;
            if (currentLine < startLine)
                continue;
            if (currentLine > endLine)
                break;

            if (line.IndexOf('\0') >= 0)
                return null;

            var formatted = FormatCitedLine(displayRelativePath, currentLine, line);
            var separatorLen = sb.Length > 0 ? 1 : 0;
            if (sb.Length + separatorLen + formatted.Length > maxChars)
            {
                if (sb.Length == 0)
                {
                    var allowed = Math.Max(1, maxChars);
                    sb.Append(formatted.AsSpan(0, Math.Min(formatted.Length, allowed)));
                    actualStart = currentLine;
                    actualEnd = currentLine;
                }
                break;
            }

            if (separatorLen > 0)
                sb.Append('\n');
            sb.Append(formatted);

            if (actualStart == 0)
                actualStart = currentLine;
            actualEnd = currentLine;
        }

        if (actualStart == 0)
            return null;

        return new CodeSnippet
        {
            FilePath = displayRelativePath,
            Content = sb.ToString(),
            StartLine = actualStart,
            EndLine = actualEnd
        };
    }

    private async Task<CodeSnippet?> ReadBoundedGitBlobSnippetAsync(
        string gitRoot,
        string verifiedSha,
        string gitRelativePath,
        string displayRelativePath,
        FileSpec spec,
        int maxLines,
        int maxChars,
        CancellationToken ct)
    {
        if (!await IsRegularBlobAtCommitAsync(gitRoot, verifiedSha, gitRelativePath, ct).ConfigureAwait(false))
            return null;

        var run = await RunGitAsync(
            gitRoot,
            new[]
            {
                "-C", gitRoot,
                "-c", "core.pager=cat",
                "show",
                $"{verifiedSha}:{gitRelativePath}"
            },
            DefaultMaxGitStdoutChars,
            ct).ConfigureAwait(false);

        if (!run.Success || run.StdOut.IndexOf('\0') >= 0)
            return null;

        var (startLine, endLine) = ComputeSnippetRange(spec, maxLines);
        var sb = new StringBuilder();
        var actualStart = 0;
        var actualEnd = 0;
        var currentLine = 0;

        using var reader = new StringReader(run.StdOut);
        while (true)
        {
            var line = reader.ReadLine();
            if (line is null)
                break;

            currentLine++;
            if (currentLine < startLine)
                continue;
            if (currentLine > endLine)
                break;

            var formatted = FormatCitedLine(displayRelativePath, currentLine, line);
            var separatorLen = sb.Length > 0 ? 1 : 0;
            if (sb.Length + separatorLen + formatted.Length > maxChars)
            {
                if (sb.Length == 0)
                {
                    var allowed = Math.Max(1, maxChars);
                    sb.Append(formatted.AsSpan(0, Math.Min(formatted.Length, allowed)));
                    actualStart = currentLine;
                    actualEnd = currentLine;
                }
                break;
            }

            if (separatorLen > 0)
                sb.Append('\n');
            sb.Append(formatted);

            if (actualStart == 0)
                actualStart = currentLine;
            actualEnd = currentLine;
        }

        if (actualStart == 0)
            return null;

        return new CodeSnippet
        {
            FilePath = displayRelativePath,
            Content = sb.ToString(),
            StartLine = actualStart,
            EndLine = actualEnd
        };
    }

    private async Task<GitProcessResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        int maxStdoutChars,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitBinary,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Strip parent secrets from child git processes.
        ProcessEnvironmentAllowlist.Apply(psi, _configuration);
        psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
        psi.EnvironmentVariables["GIT_PAGER"] = "cat";
        psi.EnvironmentVariables["LC_ALL"] = "C";

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                return new GitProcessResult(false, -1, string.Empty, "Failed to start git process", false, false);
            }
        }
        catch (Exception ex)
        {
            return new GitProcessResult(false, -1, string.Empty, ex.Message, false, false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_gitTimeout);

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxStdoutChars, timeoutCts.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, DefaultMaxGitStderrChars, timeoutCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
        }

        var (stdout, stdoutTruncated) = await SafeAwaitStreamAsync(stdoutTask).ConfigureAwait(false);
        var (stderr, _) = await SafeAwaitStreamAsync(stderrTask).ConfigureAwait(false);

        var exitCode = process.HasExited ? process.ExitCode : -1;
        return new GitProcessResult(
            Success: !timedOut && exitCode == 0,
            ExitCode: exitCode,
            StdOut: stdout,
            StdErr: stderr,
            TimedOut: timedOut,
            Truncated: stdoutTruncated);
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(
        StreamReader reader,
        int maxChars,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            if (!truncated)
            {
                var remaining = maxChars - sb.Length;
                if (remaining <= 0)
                {
                    truncated = true;
                }
                else if (read <= remaining)
                {
                    sb.Append(buffer, 0, read);
                }
                else
                {
                    sb.Append(buffer, 0, remaining);
                    truncated = true;
                }
            }
        }

        return (sb.ToString(), truncated);
    }

    private static async Task<(string Text, bool Truncated)> SafeAwaitStreamAsync(
        Task<(string Text, bool Truncated)> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (string.Empty, true);
        }
        catch (IOException)
        {
            return (string.Empty, true);
        }
    }

    internal static List<ParsedCommit> ParseGitLogOutput(string output)
    {
        var commits = new List<ParsedCommit>();
        if (string.IsNullOrEmpty(output))
            return commits;

        var records = output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries);
        foreach (var record in records)
        {
            var lines = record.Split('\n');
            if (lines.Length == 0)
                continue;

            var header = lines[0].TrimEnd('\r');
            var fields = header.Split('\x1f');
            if (fields.Length < 4)
                continue;

            var sha = fields[0].Trim();
            var dateStr = fields[1].Trim();
            var author = fields[2].Trim();
            var subject = fields[3].Trim();

            var timestamp = DateTimeOffset.TryParse(
                dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                ? dto.UtcDateTime
                : DateTime.UtcNow;

            var additions = 0;
            var deletions = 0;
            var files = new List<string>();

            for (var i = 1; i < lines.Length; i++)
            {
                var statLine = lines[i].TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(statLine))
                    continue;

                var parts = statLine.Split('\t');
                if (parts.Length < 3)
                    continue;

                if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a))
                    additions += a;
                if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var d))
                    deletions += d;

                var filePath = parts[2].Trim();
                if (filePath.Length > 0)
                    files.Add(filePath);
            }

            commits.Add(new ParsedCommit(sha, timestamp, author, subject, additions, deletions, files));
        }

        return commits;
    }

    private sealed record BlameCommitMeta(string Author, string Date);

    internal static List<string> ParseGitBlamePorcelain(
        string porcelainOutput,
        string displayRelativePath,
        int maxEntries)
    {
        var entries = new List<string>();
        if (string.IsNullOrEmpty(porcelainOutput) || maxEntries <= 0)
            return entries;

        var metaBySha = new Dictionary<string, BlameCommitMeta>(StringComparer.OrdinalIgnoreCase);
        string? currentSha = null;
        var currentLineNo = 0;
        string? pendingAuthor = null;
        string? pendingDate = null;

        using var reader = new StringReader(porcelainOutput);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (entries.Count >= maxEntries)
                break;

            if (line.Length > 0 && line[0] == '\t')
            {
                if (currentSha is not null && currentLineNo > 0)
                {
                    if (!metaBySha.TryGetValue(currentSha, out var meta))
                    {
                        meta = new BlameCommitMeta(
                            pendingAuthor ?? "unknown",
                            pendingDate ?? "unknown-date");
                        metaBySha[currentSha] = meta;
                    }
                    else if (pendingAuthor is not null || pendingDate is not null)
                    {
                        meta = new BlameCommitMeta(
                            pendingAuthor ?? meta.Author,
                            pendingDate ?? meta.Date);
                        metaBySha[currentSha] = meta;
                    }

                    var codeLine = TruncateLine(line[1..].TrimEnd('\r'), 200);
                    entries.Add(
                        $"{displayRelativePath}:{currentLineNo} [{ShortSha(currentSha)}] " +
                        $"{meta.Date} {meta.Author}: {codeLine}");
                }

                currentSha = null;
                currentLineNo = 0;
                pendingAuthor = null;
                pendingDate = null;
                continue;
            }

            if (currentSha is null)
            {
                // Header line: "<40-char-sha> <orig-line> <final-line> [<num-lines>]"
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3
                    && IsHexSha(parts[0])
                    && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var finalLine))
                {
                    currentSha = parts[0];
                    currentLineNo = finalLine;
                }
                continue;
            }

            if (line.StartsWith("author ", StringComparison.Ordinal))
            {
                pendingAuthor = line["author ".Length..].Trim();
            }
            else if (line.StartsWith("author-time ", StringComparison.Ordinal))
            {
                var rawUnix = line["author-time ".Length..].Trim();
                if (long.TryParse(rawUnix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
                {
                    pendingDate = DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                        .UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
            }
        }

        return entries;
    }

    private static List<FileSpec> BuildBlameCandidates(
        IReadOnlyList<string>? relevantFiles,
        IReadOnlyList<string> commitFiles)
    {
        var list = new List<FileSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (relevantFiles is not null)
        {
            foreach (var raw in relevantFiles)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var spec = ParseFileSpec(raw);
                if (spec.RawPath.Length > 0 && seen.Add(spec.RawPath))
                    list.Add(spec);
            }
        }

        foreach (var file in commitFiles)
        {
            if (!string.IsNullOrWhiteSpace(file) && seen.Add(file))
                list.Add(new FileSpec(file, null, null, null));
        }

        return list;
    }

    private static (int StartLine, int LineCount) ComputeBlameRange(FileSpec spec, int maxLines)
    {
        if (spec.StartLine is int s && spec.EndLine is int e)
        {
            var count = Math.Clamp(e - s + 1, 1, maxLines);
            return (Math.Max(1, s), count);
        }

        if (spec.TargetLine is int target)
        {
            var half = maxLines / 2;
            var start = Math.Max(1, target - half);
            return (start, maxLines);
        }

        return (1, maxLines);
    }

    private static (int StartLine, int EndLine) ComputeSnippetRange(FileSpec spec, int maxLines)
    {
        if (spec.StartLine is int s && spec.EndLine is int e)
        {
            var clampedStart = Math.Max(1, s);
            var clampedEnd = Math.Min(e, clampedStart + maxLines - 1);
            return (clampedStart, Math.Max(clampedStart, clampedEnd));
        }

        if (spec.TargetLine is int target)
        {
            var half = maxLines / 2;
            var start = Math.Max(1, target - half);
            return (start, start + maxLines - 1);
        }

        return (1, maxLines);
    }

    private static string FormatCitedLine(string relativePath, int lineNumber, string line)
    {
        return $"{relativePath}:{lineNumber}: {TruncateLine(line, DefaultMaxLineLength)}";
    }

    private static string TruncateLine(string line, int maxLength)
    {
        if (line.Length <= maxLength)
            return line;
        return line[..maxLength] + "... [truncated]";
    }

    private static async Task<bool> LooksBinaryFileAsync(string path, CancellationToken ct)
    {
        var probe = new byte[4096];
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 4096, useAsync: true);
        var read = await stream.ReadAsync(probe.AsMemory(0, probe.Length), ct).ConfigureAwait(false);
        for (var i = 0; i < read; i++)
        {
            if (probe[i] == 0)
                return true;
        }

        return false;
    }

    private static string? TryCanonicalizeExistingDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return null;

        try
        {
            var canonical = PathValidator.ResolveLinks(Path.GetFullPath(dir))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Directory.Exists(canonical) ? canonical : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryGetGitRelativePath(string canonicalGitRoot, string canonicalFilePath)
    {
        try
        {
            PathValidator.EnsureWithin(canonicalFilePath, canonicalGitRoot);
            var rel = Path.GetRelativePath(canonicalGitRoot, canonicalFilePath).Replace('\\', '/');
            return IsDisallowedRelativePath(rel) ? null : rel;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsDisallowedRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath == "."
            || relativePath == ".."
            || relativePath.StartsWith("../", StringComparison.Ordinal)
            || relativePath.StartsWith('/'))
        {
            return true;
        }

        if (string.Equals(relativePath, ".git", StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
            || relativePath.Contains("/.git/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7f)
                return true;
        }

        return false;
    }

    private static GitHistoryContext FailGitHistory(string reason) =>
        new()
        {
            DiffSummary = $"Git history collection failed: {reason}"
        };
}
