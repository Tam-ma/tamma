namespace Tamma.Api.Services.RunnerChannel;

/// <summary>DCB event types of the runner channel. Every message in either direction is an event
/// tagged with the tenant, the session and the run.</summary>
public static class RunnerChannelEventTypes
{
    /// <summary>A runner proved its run with the job's OIDC token and got a run token.</summary>
    public const string SessionOpened = "RUNNER.CHANNEL_SESSION.OPENED";

    /// <summary>A session request was refused (platform scope: the caller is not trusted yet).</summary>
    public const string SessionRefused = "RUNNER.CHANNEL_SESSION.REFUSED";

    public const string Connected = "RUNNER.CHANNEL.CONNECTED";
    public const string Disconnected = "RUNNER.CHANNEL.DISCONNECTED";

    public const string MessageReceived = "RUNNER.MESSAGE.RECEIVED";
    public const string MessageSent = "RUNNER.MESSAGE.SENT";
}
