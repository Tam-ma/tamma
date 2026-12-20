namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// The live channel between the runner in a tenant's GitHub Actions job and the tenant's
/// Orchestrator (config section <c>RunnerChannel</c>). The channel is on when
/// <see cref="PublicUrl"/> is set: Tamma then puts the URL and the tenant id in the dispatched
/// run's <c>agent_config_json</c>. A separate job of the run trades its GitHub OIDC token for a
/// single-use ticket; the agent's job opens the socket with it and gets a run token back over the
/// socket. The agent's job itself never holds an OIDC token. Nothing secret travels in the dispatch inputs, which public repositories show.
/// </summary>
public sealed class RunnerChannelOptions
{
    public const string SectionName = "RunnerChannel";

    /// <summary>The API's public base URL the runner reaches (https), e.g. <c>https://api.tamma.dev</c>.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The audience the runner requests its GitHub OIDC token for; the server accepts no other.</summary>
    public string Audience { get; set; } = "tamma-runner-channel";

    /// <summary>
    /// The longest a run token stays valid: GitHub's longest job on its own runners. A token also
    /// stops opening sockets as soon as Tamma has the run's result.
    /// </summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// How long a ticket waits to be spent: the time between the <c>tamma-channel</c> job and the
    /// agent's job opening its socket (queueing for a runner included).
    /// </summary>
    public TimeSpan TicketLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The longest one message's handler may take; the reply is then an error.</summary>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a new socket has to send its <c>auth</c> message.</summary>
    public TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often a tenant's runner-channel records that could not be saved are tried again.</summary>
    public TimeSpan RecordRetryInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The largest message a runner may send.</summary>
    public int MaxMessageBytes { get; set; } = 256 * 1024;

    public bool Enabled => !string.IsNullOrWhiteSpace(PublicUrl);
}
