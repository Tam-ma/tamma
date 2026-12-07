using System.Text;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.Runner;
using Tamma.Core.Logging;
using Tamma.Core.ProjectSetup;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.ProjectSetup;

/// <summary>
/// The two platform steps of the <c>project-setup</c> flow, behind engine-only routes:
/// <list type="bullet">
///   <item><b>Scan</b> (read): the default branch, the root file names (for the stack
///     suggestion), the existing <c>.tamma/config.json</c> choices and the runner state.</item>
///   <item><b>Bootstrap</b> (write): one pull request from <c>tamma/project-setup</c> with the
///     merged <c>.tamma/config.json</c> and the Tamma agent runner set (only the runner files
///     that are absent or at another version; a locally edited runner is kept). Never the
///     default branch.</item>
/// </list>
/// Both never throw on platform errors: they answer a typed failure code. The tenant↔repo
/// guard runs before any driver is resolved.
/// </summary>
public interface IProjectSetupService
{
    Task<ProjectScanResult> ScanAsync(Guid? tenantId, string repo, CancellationToken ct = default);

    Task<ProjectBootstrapResult> BootstrapAsync(Guid? tenantId, string repo, ProjectBootstrapRequest request, CancellationToken ct = default);
}

/// <summary>The person's choices the bootstrap writes.</summary>
public sealed record ProjectBootstrapRequest(string? TemplateKey, string? Conventions, IReadOnlyList<string>? Environments);

public sealed record ProjectScanResult
{
    public required bool Success { get; init; }
    public string? DefaultBranch { get; init; }
    public IReadOnlyList<string> RootFiles { get; init; } = [];
    public bool ConfigExists { get; init; }
    public string? CurrentTemplate { get; init; }
    public IReadOnlyList<string> CurrentEnvironments { get; init; } = [];

    /// <summary><c>current</c>, <c>absent</c>, <c>drifted</c> or <c>customized</c>.</summary>
    public string? RunnerState { get; init; }

    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
}

public static class ProjectBootstrapOutcomes
{
    /// <summary>The bootstrap pull request is open.</summary>
    public const string Opened = "opened";

    /// <summary>The default branch already holds the same config and a runner; nothing written.</summary>
    public const string Unchanged = "unchanged";

    public const string Failed = "failed";
}

public sealed record ProjectBootstrapResult
{
    public required bool Success { get; init; }
    public required string Outcome { get; init; }
    public string? Branch { get; init; }
    public int PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>Runner files left alone because they were edited locally.</summary>
    public IReadOnlyList<string> KeptFiles { get; init; } = [];

    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
}

public static class ProjectSetupFailureCodes
{
    public const string RepoNotAuthorized = "REPO_NOT_AUTHORIZED";
    public const string InvalidRepo = "INVALID_REPO";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string InvalidConfig = "INVALID_CONFIG";
    public const string PlatformNotConfigured = "PLATFORM_NOT_CONFIGURED";
    public const string PlatformUnsupported = "PLATFORM_UNSUPPORTED";
    public const string PlatformError = "PLATFORM_ERROR";
    public const string SetupBranchExists = "SETUP_BRANCH_EXISTS";
}

/// <inheritdoc cref="IProjectSetupService" />
public sealed class ProjectSetupService : IProjectSetupService
{
    private readonly IGitRepoAuthorizer _authorizer;
    private readonly IPlatformResolver _platformResolver;
    private readonly IInstallationRepository _installations;
    private readonly IRunnerTemplate _template;
    private readonly ILogger<ProjectSetupService> _logger;

    public ProjectSetupService(
        IGitRepoAuthorizer authorizer,
        IPlatformResolver platformResolver,
        IInstallationRepository installations,
        IRunnerTemplate template,
        ILogger<ProjectSetupService> logger)
    {
        _authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        _platformResolver = platformResolver ?? throw new ArgumentNullException(nameof(platformResolver));
        _installations = installations ?? throw new ArgumentNullException(nameof(installations));
        _template = template ?? throw new ArgumentNullException(nameof(template));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ===================================================================
    // Scan
    // ===================================================================

    public async Task<ProjectScanResult> ScanAsync(Guid? tenantId, string repo, CancellationToken ct = default)
    {
        try
        {
            var target = await OpenAsync(tenantId, repo, ct).ConfigureAwait(false);
            if (target.FailureCode is { } code)
                return new ProjectScanResult { Success = false, FailureCode = code, FailureReason = target.FailureReason };

            var client = target.Driver!.Client;
            var (owner, name, branch) = (target.Owner!, target.Name!, target.DefaultBranch!);

            // The listing only feeds a suggestion: a driver without it suggests nothing.
            IReadOnlyList<string> rootFiles = [];
            var listing = await client.ListDirectoryAsync(owner, name, "", branch, ct).ConfigureAwait(false);
            if (listing is PlatformResult<IReadOnlyList<PModels.RepoEntry>>.Ok listed)
                rootFiles = listed.Value.Select(e => e.Name).ToList();

            var config = await ReadTextAsync(client, owner, name, ProjectConfig.Path, branch, ct).ConfigureAwait(false);
            if (config.Error is not null)
                return new ProjectScanResult { Success = false, FailureCode = ProjectSetupFailureCodes.PlatformError, FailureReason = config.Error };
            var (template, environments) = ProjectConfig.Read(config.Text);

            var runner = await RunnerFilesAsync(client, owner, name, branch, ct).ConfigureAwait(false);
            if (runner.Error is not null)
                return new ProjectScanResult { Success = false, FailureCode = ProjectSetupFailureCodes.PlatformError, FailureReason = runner.Error };

            return new ProjectScanResult
            {
                Success = true,
                DefaultBranch = branch,
                RootFiles = rootFiles,
                ConfigExists = config.Text is not null,
                CurrentTemplate = template,
                CurrentEnvironments = environments,
                RunnerState = runner.Worst.ToWire(),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "project setup scan threw for {Repo}", LogSanitizer.Clean(repo));
            return new ProjectScanResult { Success = false, FailureCode = ProjectSetupFailureCodes.PlatformError, FailureReason = "an unexpected error occurred reading the repository" };
        }
    }

    // ===================================================================
    // Bootstrap
    // ===================================================================

    public async Task<ProjectBootstrapResult> BootstrapAsync(
        Guid? tenantId, string repo, ProjectBootstrapRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await BootstrapCoreAsync(tenantId, repo, request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "project setup bootstrap threw for {Repo}", LogSanitizer.Clean(repo));
            return Fail(ProjectSetupFailureCodes.PlatformError, "an unexpected error occurred opening the bootstrap pull request");
        }
    }

    private async Task<ProjectBootstrapResult> BootstrapCoreAsync(
        Guid? tenantId, string repo, ProjectBootstrapRequest request, CancellationToken ct)
    {
        var environments = ProjectEnvironments.Normalize(request.Environments);
        if (ProjectSetupWork.AnswerValid(request.TemplateKey, request.Conventions, environments) is { } invalid)
            return Fail(ProjectSetupFailureCodes.InvalidRequest, invalid);

        var target = await OpenAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (target.FailureCode is { } code)
            return Fail(code, target.FailureReason!);

        var client = target.Driver!.Client;
        var (owner, name, defaultBranch) = (target.Owner!, target.Name!, target.DefaultBranch!);

        // ── What changes against the default branch; nothing to change means no pull request ──
        var planned = await PlanChangesAsync(client, owner, name, defaultBranch, request, environments, ct).ConfigureAwait(false);
        if (planned.Failure is { } plannedFail) return plannedFail;
        var (changes, kept) = (planned.Changes, planned.Kept);
        if (changes.Count == 0)
            return new ProjectBootstrapResult { Success = true, Outcome = ProjectBootstrapOutcomes.Unchanged, KeptFiles = kept };

        // ── Branch: reuse it while its pull request is open; never touch a branch Tamma cannot account for ──
        var branch = ProjectSetupWork.BootstrapBranch;
        PModels.PullRequest? openPr = null;
        var existing = await client.GetBranchAsync(owner, name, branch, ct).ConfigureAwait(false);
        switch (existing)
        {
            case PlatformResult<PModels.Branch>.Ok:
            {
                var open = await client.ListOpenPullRequestsForBranchAsync(owner, name, branch, defaultBranch, ct).ConfigureAwait(false);
                if (open is not PlatformResult<IReadOnlyList<PModels.PullRequest>>.Ok openOk)
                    return StepFail("list open pull requests", open);
                openPr = openOk.Value.Count > 0 ? openOk.Value[0] : null;
                if (openPr is null)
                    return Fail(ProjectSetupFailureCodes.SetupBranchExists,
                        $"branch {branch} exists with no open pull request into {defaultBranch}; delete or rename it, then run setup again");

                // Changes on the open pull request are kept: plan against its branch, not the default.
                var onBranch = await PlanChangesAsync(client, owner, name, branch, request, environments, ct).ConfigureAwait(false);
                if (onBranch.Failure is { } branchFail) return branchFail;
                (changes, kept) = (onBranch.Changes, onBranch.Kept);
                break;
            }
            case PlatformResult<PModels.Branch>.Failed { Error: PlatformError.NotFound }:
            {
                var tip = await client.GetBranchAsync(owner, name, defaultBranch, ct).ConfigureAwait(false);
                if (tip is not PlatformResult<PModels.Branch>.Ok tipOk)
                    return StepFail("read default branch", tip);
                var created = await client.CreateBranchAsync(
                    new PModels.CreateBranchRequest(owner, name, branch, tipOk.Value.Sha), ct).ConfigureAwait(false);
                if (created is not PlatformResult<PModels.Branch>.Ok)
                    return StepFail("create setup branch", created);
                break;
            }
            default:
                return StepFail("read setup branch", existing);
        }

        if (changes.Count > 0)
        {
            var commit = await client.CommitFilesAsync(new PModels.CommitFilesRequest(
                owner, name, branch, "chore: set up Tamma (conventions, environments, agent runner)", changes), ct).ConfigureAwait(false);
            if (commit is not PlatformResult<PModels.FileCommit>.Ok)
                return StepFail("commit setup files", commit);
        }

        var paths = changes.Select(c => c.Path).ToList();
        var pr = openPr;
        if (pr is null)
        {
            var opened = await client.OpenPullRequestAsync(new PModels.OpenPullRequestRequest(
                owner, name, "Set up Tamma", branch, defaultBranch,
                PullRequestBody(request.TemplateKey!.Trim(), environments, paths, kept)), ct).ConfigureAwait(false);
            if (opened is not PlatformResult<PModels.PullRequest>.Ok openedOk)
                return StepFail("open pull request", opened);
            pr = openedOk.Value;
        }

        return new ProjectBootstrapResult
        {
            Success = true,
            Outcome = ProjectBootstrapOutcomes.Opened,
            Branch = branch,
            PullRequestNumber = int.TryParse(pr.Number, out var n) ? n : 0,
            PullRequestUrl = pr.HtmlUrl,
            Files = paths,
            KeptFiles = kept,
        };
    }

    private string PullRequestBody(string templateKey, IReadOnlyList<string> environments, IReadOnlyList<string> files, IReadOnlyList<string> kept) =>
        $"""
        Sets up this repository for Tamma.

        - Conventions template: `{templateKey}` (the edited text is in `{ProjectConfig.Path}`)
        - Environments: {string.Join(", ", environments.Select(e => $"`{e}`"))}. `local`, `dev`, `qa` and `staging` are labels the access table knows; any other name is treated as prod.
        - Agent runner: {_template.Version.Trim()}

        Files:
        {string.Join("\n", files.Select(f => $"- `{f}`"))}
        {(kept.Count == 0 ? "" : "\nKept as they are (edited locally): " + string.Join(", ", kept.Select(k => $"`{k}`")) + "\n")}
        After merging, add the `ANTHROPIC_API_KEY` repository secret (Settings → Secrets and variables → Actions).
        The agent key stays in GitHub Actions; Tamma never reads it.

        Merge this pull request to finish setup. Tamma then checks for CI and `.gitignore` and files an issue for anything missing.
        """;

    // ===================================================================
    // Shared reads
    // ===================================================================

    private sealed record Target(
        string? FailureCode, string? FailureReason,
        IGitPlatformDriver? Driver = null, string? Owner = null, string? Name = null, string? DefaultBranch = null);

    private async Task<Target> OpenAsync(Guid? tenantId, string repo, CancellationToken ct)
    {
        // The guard runs first — before parsing, driver resolution or any platform call.
        var authz = await _authorizer.AuthorizeAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (!authz.Allowed)
            return new Target(ProjectSetupFailureCodes.RepoNotAuthorized, authz.Reason ?? "repository not authorized for this tenant");

        var parts = string.IsNullOrWhiteSpace(repo) ? [] : repo.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            return new Target(ProjectSetupFailureCodes.InvalidRepo, $"Invalid repository '{repo}' (expected 'owner/repo')");

        var driver = await RepoDriverResolver.ResolveAsync(_installations, _platformResolver, _logger, tenantId, repo, ct).ConfigureAwait(false);
        if (driver is null)
            return new Target(ProjectSetupFailureCodes.PlatformNotConfigured, "No platform driver resolved for this tenant/repo — connect the GitHub App first.");
        // SaaS setup writes the GitHub Actions runner; a platform without file writes or
        // dispatched workflows cannot host it.
        if (driver.Kind == PlatformKind.GitLab || !driver.Capabilities.Contains(PlatformCapability.FileWrites))
            return new Target(ProjectSetupFailureCodes.PlatformUnsupported,
                $"Project setup needs a platform that runs the Tamma agent runner and accepts file commits; {driver.Kind} does not.");

        var info = await driver.Client.GetRepoAsync(parts[0], parts[1], ct).ConfigureAwait(false);
        if (info is not PlatformResult<PModels.Repo>.Ok { Value.DefaultBranch: { Length: > 0 } defaultBranch })
            return new Target(ProjectSetupFailureCodes.PlatformError, $"read repository failed: {Describe(info)}");

        return new Target(null, null, driver, parts[0], parts[1], defaultBranch);
    }

    private sealed record PlannedChanges(
        List<PModels.CommitFileChange> Changes, List<string> Kept, ProjectBootstrapResult? Failure);

    /// <summary>The config (merged into what <paramref name="ref"/> holds) and the runner files that are absent or drifted there.</summary>
    private async Task<PlannedChanges> PlanChangesAsync(
        IGitPlatformClient client, string owner, string name, string @ref,
        ProjectBootstrapRequest request, IReadOnlyList<string> environments, CancellationToken ct)
    {
        var config = await ReadTextAsync(client, owner, name, ProjectConfig.Path, @ref, ct).ConfigureAwait(false);
        if (config.Error is not null) return new([], [], Fail(ProjectSetupFailureCodes.PlatformError, config.Error));
        var merged = ProjectConfig.Merge(config.Text, request.Conventions!.Trim(), request.TemplateKey!.Trim(), environments);
        if (merged is null)
            return new([], [], Fail(ProjectSetupFailureCodes.InvalidConfig,
                $"{ProjectConfig.Path} on {@ref} is not a JSON object; fix it, then run setup again"));

        var runner = await RunnerFilesAsync(client, owner, name, @ref, ct).ConfigureAwait(false);
        if (runner.Error is not null) return new([], [], Fail(ProjectSetupFailureCodes.PlatformError, runner.Error));

        var changes = new List<PModels.CommitFileChange>();
        if (!string.Equals(config.Text, merged, StringComparison.Ordinal))
            changes.Add(new PModels.CommitFileChange(ProjectConfig.Path, Encoding.UTF8.GetBytes(merged), false));
        foreach (var (file, state) in runner.Files)
            if (state is RunnerInstallState.Absent or RunnerInstallState.Drifted)
                changes.Add(new PModels.CommitFileChange(file.RepoPath, file.Content, file.Executable));
        var kept = runner.Files.Where(f => f.State == RunnerInstallState.Customized).Select(f => f.File.RepoPath).ToList();
        return new(changes, kept, null);
    }

    private static async Task<(string? Text, string? Error)> ReadTextAsync(
        IGitPlatformClient client, string owner, string name, string path, string @ref, CancellationToken ct)
    {
        var read = await client.GetFileContentAsync(new PModels.GetFileContentRequest(owner, name, path, @ref), ct).ConfigureAwait(false);
        return read switch
        {
            PlatformResult<byte[]>.Ok ok => (Encoding.UTF8.GetString(ok.Value), null),
            PlatformResult<byte[]>.Failed { Error: PlatformError.NotFound } => (null, null),
            _ => (null, $"read {path} failed: {Describe(read)}"),
        };
    }

    private async Task<(List<(RunnerTemplateFile File, RunnerInstallState State)> Files, RunnerInstallState Worst, string? Error)> RunnerFilesAsync(
        IGitPlatformClient client, string owner, string name, string @ref, CancellationToken ct)
    {
        var files = new List<(RunnerTemplateFile, RunnerInstallState)>();
        var worst = RunnerInstallState.Current;
        foreach (var shipped in _template.Files)
        {
            var read = await client.GetFileContentAsync(
                new PModels.GetFileContentRequest(owner, name, shipped.RepoPath, @ref), ct).ConfigureAwait(false);
            RunnerInstallState state;
            switch (read)
            {
                case PlatformResult<byte[]>.Failed { Error: PlatformError.NotFound }:
                    state = RunnerInstallState.Absent;
                    break;
                case PlatformResult<byte[]>.Ok ok:
                    state = ok.Value.AsSpan().SequenceEqual(shipped.Content) ? RunnerInstallState.Current
                        : !string.Equals(RunnerVersionMarker.Parse(ok.Value), _template.Version, StringComparison.Ordinal) ? RunnerInstallState.Drifted
                        : RunnerInstallState.Customized;
                    break;
                default:
                    return ([], worst, $"read {shipped.RepoPath} failed: {Describe(read)}");
            }
            files.Add((shipped, state));
            if (state > worst) worst = state;
        }
        return (files, worst, null);
    }

    private static ProjectBootstrapResult Fail(string code, string reason) => new()
    {
        Success = false, Outcome = ProjectBootstrapOutcomes.Failed, FailureCode = code, FailureReason = reason,
    };

    private static ProjectBootstrapResult StepFail<T>(string step, PlatformResult<T> result)
        => Fail(ProjectSetupFailureCodes.PlatformError, $"{step} failed: {Describe(result)}");

    /// <summary>Key-free description of a failed platform result.</summary>
    private static string Describe<T>(PlatformResult<T> result) => result switch
    {
        PlatformResult<T>.Failed { Error: PlatformError.InvalidRequest ir } => $"invalid request ({ir.Code})",
        PlatformResult<T>.Failed f => f.Error.GetType().Name,
        PlatformResult<T>.ServiceUnavailable => "platform driver not wired",
        _ => "unexpected platform response",
    };
}
