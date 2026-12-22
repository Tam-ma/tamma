using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.FlowStore;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>A flow store in memory, signed with a key made for the test. Its prompts are made up.</summary>
internal sealed class SignedPromptStore : IBrainFlowObjectStore
{
    public const string KeyId = "made-up";
    private readonly Ed25519PrivateKeyParameters _key = new(new SecureRandom());

    public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public List<string> Asked { get; } = new();
    public bool Down { get; set; }
    /// <summary>A key whose read fails as if the store went away.</summary>
    public string? DownAt { get; set; }

    public BrainFlowStoreOptions Options => new()
    {
        PublicKeys = new Dictionary<string, string> { [KeyId] = Base64Url(_key.GeneratePublicKey().GetEncoded()) },
        Refresh = TimeSpan.FromMilliseconds(20),
    };

    public static string File(string body, int version = 1, string extra = "") => $"---\nversion: {version}\n{extra}---\n{body}";

    public static string PathOf(string name, string file) => $"prompts/{name}/{StoreText.Sha256Of(Encoding.UTF8.GetBytes(file))}.md";

    /// <summary>Publishes the files and an index that lists them. <paramref name="change"/> edits the index's prompts before signing.</summary>
    public void Publish(long seq, IReadOnlyDictionary<string, string> files, Action<JsonObject>? change = null, bool signed = true, string target = "brain")
    {
        var prompts = new JsonObject();
        foreach (var (name, file) in files)
        {
            var bytes = Encoding.UTF8.GetBytes(file);
            Objects[$"production/{PathOf(name, file)}"] = bytes;
            prompts[name] = new JsonObject
            {
                ["path"] = PathOf(name, file), ["sha256"] = StoreText.Sha256Of(bytes), ["size"] = bytes.Length, ["version"] = 1,
            };
        }
        change?.Invoke(prompts);
        var payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = "tamma.flow-index.v1", ["target"] = target, ["channel"] = "production", ["seq"] = seq,
            ["commit"] = new string('a', 40), ["flows"] = new JsonObject(), ["prompts"] = prompts,
        }.ToJsonString());
        var signer = new Ed25519Signer();
        signer.Init(true, signed ? _key : new Ed25519PrivateKeyParameters(new SecureRandom()));
        var message = "tamma-flow-index.v1\n"u8.ToArray().Concat(payload).ToArray();
        signer.BlockUpdate(message, 0, message.Length);
        Objects["production/index.json"] = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = "tamma.signed-flow-index.v1", ["payload"] = Base64Url(payload),
            ["signatures"] = new JsonArray(new JsonObject { ["key_id"] = KeyId, ["sig"] = Base64Url(signer.GenerateSignature()) }),
        }.ToJsonString());
    }

    public Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct)
    {
        Asked.Add(key);
        if (Down || key == DownAt) throw new BrainFlowRefusedException(BrainFlowReasons.Unreachable);
        return Task.FromResult(Objects.GetValueOrDefault(key));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>The kept copy in memory, with the same rule as the database: only a higher number, or the same set, replaces the kept one.</summary>
internal sealed class InMemoryKeptPrompts : IKeptPrompts
{
    public Dictionary<string, KeptPromptSet> Sets { get; } = new();
    public Dictionary<string, byte[]> Texts { get; } = new();

    /// <summary>What another API process does between this one's check and its write.</summary>
    public Action? BeforeKeep { get; set; }

    public Task<KeptPromptSet?> FindSetAsync(string store, CancellationToken ct) => Task.FromResult(Sets.GetValueOrDefault(store));

    public Task<IReadOnlyDictionary<string, byte[]>> FindTextsAsync(IReadOnlyCollection<string> sha256s, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, byte[]>>(Texts.Where(t => sha256s.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value));

    public HashSet<(string Store, string Role, string Sha256)> SystemPrompts { get; } = new();

    public Task<byte[]?> FindSystemPromptAsync(string store, string role, string sha256, CancellationToken ct)
        => Task.FromResult(SystemPrompts.Contains((store, role, sha256)) ? Texts.GetValueOrDefault(sha256) : null);

    public Task<bool> KeepAsync(string store, KeptPromptSet set, IReadOnlyDictionary<string, byte[]> texts, IReadOnlyDictionary<string, string> systemPrompts, CancellationToken ct)
    {
        BeforeKeep?.Invoke();
        foreach (var (sha256, content) in texts) Texts[sha256] = content;
        if (Sets.TryGetValue(store, out var kept) && (kept.Seq > set.Seq || (kept.Seq == set.Seq && kept.PayloadSha256 != set.PayloadSha256))) return Task.FromResult(false);
        Sets[store] = set;
        foreach (var (role, sha256) in systemPrompts) SystemPrompts.Add((store, role, sha256));
        return Task.FromResult(true);
    }
}
