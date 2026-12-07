using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>Who a runner is, read from its job's verified GitHub OIDC token.</summary>
/// <param name="Repository"><c>owner/repo</c>.</param>
/// <param name="RunId">The Actions run id.</param>
/// <param name="WorkflowRef"><c>owner/repo/.github/workflows/file.yml@ref</c>.</param>
/// <param name="EventName">The event that started the run (<c>workflow_dispatch</c> for Tamma's runs).</param>
/// <param name="Ref">The ref the run is on, e.g. <c>refs/heads/main</c>.</param>
public sealed record RunnerIdentity(string Repository, long RunId, string WorkflowRef, string EventName, string Ref)
{
    /// <summary>The workflow file name from <see cref="WorkflowRef"/> (the part after <c>.github/workflows/</c>, before <c>@</c>).</summary>
    public string WorkflowFileName
    {
        get
        {
            var path = WorkflowRef.Split('@')[0];
            var slash = path.LastIndexOf('/');
            return slash < 0 ? path : path[(slash + 1)..];
        }
    }
}

public interface IRunnerIdentityValidator
{
    /// <summary>The runner's identity, or null when the token is not a valid GitHub Actions OIDC
    /// token for the channel's audience.</summary>
    Task<RunnerIdentity?> ValidateAsync(string idToken, CancellationToken ct);
}

/// <summary>
/// Verifies a GitHub Actions OIDC token: signed by GitHub's published keys, issued by
/// <see cref="Issuer"/>, for the channel's audience, not expired. The job asks GitHub for the
/// token itself (it needs <c>permissions: id-token: write</c>), so no secret passes through the
/// dispatch inputs and the owner's tokens are never involved.
/// </summary>
public sealed class GitHubActionsOidcValidator : IRunnerIdentityValidator
{
    public const string Issuer = "https://token.actions.githubusercontent.com";

    private const int MaxTokenLength = 16 * 1024;

    private readonly RunnerChannelOptions _options;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _configuration;
    private readonly ILogger<GitHubActionsOidcValidator> _logger;

    public GitHubActionsOidcValidator(
        RunnerChannelOptions options,
        ILogger<GitHubActionsOidcValidator> logger,
        IConfigurationManager<OpenIdConnectConfiguration>? configuration = null)
    {
        _options = options;
        _logger = logger;
        _configuration = configuration ?? new ConfigurationManager<OpenIdConnectConfiguration>(
            Issuer + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true });
    }

    public async Task<RunnerIdentity?> ValidateAsync(string idToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idToken) || idToken.Length > MaxTokenLength) return null;

        var result = await ValidateOnceAsync(idToken, ct).ConfigureAwait(false);
        if (result is { IsValid: false, Exception: SecurityTokenSignatureKeyNotFoundException })
        {
            // GitHub rotated its signing keys: read them again, once, rather than refusing every
            // runner until the cached keys expire.
            _configuration.RequestRefresh();
            result = await ValidateOnceAsync(idToken, ct).ConfigureAwait(false);
        }
        if (result is not { IsValid: true }) return null;

        string? Claim(string name) => result.Claims.TryGetValue(name, out var value) ? value?.ToString() : null;
        var repository = Claim("repository");
        var workflowRef = Claim("workflow_ref");
        var eventName = Claim("event_name");
        var gitRef = Claim("ref");
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(workflowRef)
            || string.IsNullOrWhiteSpace(eventName) || string.IsNullOrWhiteSpace(gitRef)
            || !long.TryParse(Claim("run_id"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var runId) || runId <= 0)
            return null;

        return new RunnerIdentity(repository, runId, workflowRef, eventName, gitRef);
    }

    private async Task<TokenValidationResult?> ValidateOnceAsync(string idToken, CancellationToken ct)
    {
        OpenIdConnectConfiguration oidc;
        try
        {
            oidc = await _configuration.GetConfigurationAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read GitHub's OIDC signing keys; the runner session is refused.");
            return null;
        }

        return await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = _options.Audience,
            IssuerSigningKeys = oidc.SigningKeys,
            ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        }).ConfigureAwait(false);
    }
}
