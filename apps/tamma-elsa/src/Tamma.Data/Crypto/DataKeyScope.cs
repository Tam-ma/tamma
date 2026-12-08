namespace Tamma.Data.Crypto;

/// <summary>Whose key encrypts a value: a tenant's or a user's.</summary>
public readonly record struct DataKeyScope(string Type, Guid Id)
{
    public const string TenantType = "tenant";
    public const string UserType = "user";

    public static DataKeyScope Tenant(Guid id) => new(TenantType, id);
    public static DataKeyScope User(Guid id) => new(UserType, id);

    /// <summary>Short form used inside ciphertext envelopes: <c>t.&lt;id&gt;</c> or <c>u.&lt;id&gt;</c>.</summary>
    public string Tag => (Type == TenantType ? "t" : "u") + "." + Id.ToString("N");

    public static bool TryParseTag(string tag, out DataKeyScope scope)
    {
        scope = default;
        var dot = tag.IndexOf('.');
        if (dot != 1 || !Guid.TryParseExact(tag[2..], "N", out var id)) return false;
        switch (tag[0])
        {
            case 't': scope = Tenant(id); return true;
            case 'u': scope = User(id); return true;
            default: return false;
        }
    }
}
