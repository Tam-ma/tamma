namespace Tamma.Data.Entities;

/// <summary>An install link that was used. Kept until it would have expired, so each one works once.</summary>
public class UsedInstallState
{
    public string Nonce { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
}
