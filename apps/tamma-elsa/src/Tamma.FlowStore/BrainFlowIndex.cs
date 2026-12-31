using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Tamma.FlowStore;

/// <summary>One flow version the index lists.</summary>
public sealed record BrainFlowIndexEntry(
    string FlowId, FlowSemVer Version, string Path, string Sha256, int Size, IReadOnlyDictionary<string, string?> Requires)
{
    /// <summary>The exact version of each flow this one starts.</summary>
    public IReadOnlyDictionary<string, FlowSemVer> Calls { get; init; } = new Dictionary<string, FlowSemVer>();

    public string Key => $"{FlowId}@{Version}";

    /// <summary>The engine it needs, or null when it needs something this cell does not know (which counts as not met).</summary>
    public int? RequiresEngine
    {
        get
        {
            if (Requires.Keys.Any(k => k != "engine")) return null;
            if (!Requires.TryGetValue("engine", out var need)) return 1;
            return ParseEngineRequirement(need) is > 0 and var n ? n : null;
        }
    }

    /// <summary>The pins of one version. One that is not an exact version is left out, so its caller has no pin.</summary>
    public static IReadOnlyDictionary<string, FlowSemVer> ReadCalls(JsonNode? node)
    {
        var calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        foreach (var (id, value) in node as JsonObject ?? new JsonObject())
            if (value is JsonValue v && v.TryGetValue<string>(out var text) && FlowSemVer.TryParse(text, out var version))
                calls[id] = version;
        return calls;
    }

    /// <summary>
    /// The lowest engine that meets a <c>requires.engine</c> value (<c>"&gt;=N"</c> or <c>"&gt;=N.M"</c>), or 0 when
    /// it is not one. Engines are whole numbers and a missing part counts as 0: 1 meets <c>&gt;=1.0</c>, and
    /// <c>&gt;=1.1</c> needs 2.
    /// </summary>
    public static int ParseEngineRequirement(string? text)
    {
        if (text is null || !text.StartsWith(">=", StringComparison.Ordinal)) return 0;
        var parts = new List<int>();
        foreach (var part in text[2..].Split('.'))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) return 0;
            parts.Add(n);
        }
        return parts.Skip(1).Any(p => p > 0) && parts[0] < int.MaxValue ? parts[0] + 1 : parts[0];
    }
}

/// <summary>The store's signed index (<c>docs/STORE.md</c> in the flows repo), opened and checked.</summary>
public sealed record BrainFlowIndex
{
    public const string EnvelopeSchema = "tamma.signed-flow-index.v1";
    public const string PayloadSchema = "tamma.flow-index.v1";
    public const string Target = "brain";
    private static readonly byte[] s_signedPrefix = Encoding.ASCII.GetBytes("tamma-flow-index.v1\n");

    public required long Seq { get; init; }
    public required string Commit { get; init; }
    public required string PayloadSha256 { get; init; }
    /// <summary>The envelope as read from the store.</summary>
    public required string Envelope { get; init; }
    /// <summary>The versions not newer than their flow's <c>active</c>, by flow, oldest first.</summary>
    public required IReadOnlyList<BrainFlowIndexEntry> Versions { get; init; }
    public required IReadOnlySet<string> FlowIds { get; init; }
    /// <summary>The flows switched off with <c>"enabled": false</c>: nobody can start one. Without the flag a flow is on.</summary>
    public IReadOnlySet<string> Disabled { get; init; } = new HashSet<string>();
    /// <summary>The versions marked <c>"withdrawn": true</c>: no new run in the form <c>blocks.v1</c> takes one. Sorted by flow and version.</summary>
    public IReadOnlyList<(string FlowId, FlowSemVer Version)> Withdrawn { get; init; } = Array.Empty<(string, FlowSemVer)>();
    public bool IsWithdrawn(string flowId, FlowSemVer version) => Withdrawn.Contains((flowId, version));
    /// <summary>The prompts, by <c>&lt;role&gt;/&lt;action&gt;</c> and <c>&lt;role&gt;/_system</c>. An index may have none.</summary>
    public IReadOnlyDictionary<string, BrainPromptIndexEntry> Prompts { get; init; } = new Dictionary<string, BrainPromptIndexEntry>();
    /// <summary>The names in the prompt list whose entry cannot be read; they are not in <see cref="Prompts"/>.</summary>
    public IReadOnlyList<string> UnreadablePrompts { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Opens an envelope: a trusted key must have signed it, and it must be this target and channel.
    /// <paramref name="keys"/> is null for the cell's own copy, which was verified when it was kept
    /// (its key may have been retired since).
    /// </summary>
    public static BrainFlowIndex Open(byte[] envelope, string channel, IReadOnlyDictionary<string, string>? keys)
    {
        try
        {
            var text = StoreText.DecodeUtf8(envelope);
            using var signed = JsonDocument.Parse(text);
            if (signed.RootElement.GetProperty("schema").GetString() != EnvelopeSchema)
                throw new BrainFlowRefusedException(BrainFlowReasons.BadIndex, "envelope schema");
            var payload = StoreText.DecodeBase64Url(signed.RootElement.GetProperty("payload").GetString())
                          ?? throw new BrainFlowRefusedException(BrainFlowReasons.BadIndex, "payload");
            if (keys is not null && !signed.RootElement.GetProperty("signatures").EnumerateArray().Any(s => Verifies(s, payload, keys)))
                throw new BrainFlowRefusedException(BrainFlowReasons.BadSignature);

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetString() != PayloadSchema)
                throw new BrainFlowRefusedException(BrainFlowReasons.BadIndex, "payload schema");
            if (root.GetProperty("target").GetString() != Target || root.GetProperty("channel").GetString() != channel)
                throw new BrainFlowRefusedException(BrainFlowReasons.WrongStore);

            var versions = new List<BrainFlowIndexEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var disabled = new HashSet<string>(StringComparer.Ordinal);
            var withdrawn = new List<(string FlowId, FlowSemVer Version)>();
            foreach (var flow in root.GetProperty("flows").EnumerateObject())
            {
                ids.Add(flow.Name);
                if (flow.Value.TryGetProperty("enabled", out var enabled) && !enabled.GetBoolean()) disabled.Add(flow.Name);
                withdrawn.AddRange(flow.Value.GetProperty("versions").EnumerateObject()
                    .Where(v => v.Value.TryGetProperty("withdrawn", out var mark) && mark.GetBoolean()).Select(v => (flow.Name, FlowSemVer.Parse(v.Name))));
                var active = FlowSemVer.Parse(flow.Value.GetProperty("active").GetString()!);
                versions.AddRange(flow.Value.GetProperty("versions").EnumerateObject()
                    .Select(v => Entry(flow.Name, v))
                    .Where(v => v.Version <= active));
            }
            var (prompts, unreadable) = PromptsIn(root);
            return new BrainFlowIndex
            {
                Seq = root.GetProperty("seq").GetInt64(),
                Commit = root.GetProperty("commit").GetString() ?? string.Empty,
                PayloadSha256 = StoreText.Sha256Of(payload),
                Envelope = text,
                Versions = versions.OrderBy(v => v.FlowId, StringComparer.Ordinal).ThenBy(v => v.Version).ToList(),
                FlowIds = ids,
                Disabled = disabled,
                Withdrawn = withdrawn.OrderBy(w => w.FlowId, StringComparer.Ordinal).ThenBy(w => w.Version).ToList(),
                Prompts = prompts,
                UnreadablePrompts = unreadable,
            };
        }
        catch (Exception ex) when (ex is not BrainFlowRefusedException)
        {
            // The message of a JSON error can quote the document: name the error type only.
            throw new BrainFlowRefusedException(BrainFlowReasons.BadIndex, ex.GetType().Name);
        }
    }

    /// <summary>Whether the envelope names one of these keys as a signer. It does not check the signature.</summary>
    public bool NamesKeyOf(IReadOnlyDictionary<string, string> keys)
        => JsonNode.Parse(Envelope)?["signatures"] is JsonArray signatures
           && signatures.OfType<JsonObject>().Any(s => s["key_id"] is JsonValue id && id.TryGetValue<string>(out var key) && keys.ContainsKey(key));

    /// <summary>
    /// Whether this is the index already kept with that number and hash. Refuses one with a lower number, and
    /// another one with the same number.
    /// </summary>
    public bool IsKept(long seq, string payloadSha256)
        => Seq > seq ? false
            : Seq < seq ? throw new BrainFlowRefusedException(BrainFlowReasons.IndexWentBack, $"{Seq} after {seq}")
            : PayloadSha256 == payloadSha256 ? true
            : throw new BrainFlowRefusedException(BrainFlowReasons.IndexChanged, Seq.ToString());

    /// <summary>An entry that cannot be read is left out: only the flows that name it are unavailable.</summary>
    private static (Dictionary<string, BrainPromptIndexEntry> Prompts, List<string> Unreadable) PromptsIn(JsonElement root)
    {
        var prompts = new Dictionary<string, BrainPromptIndexEntry>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        if (!root.TryGetProperty("prompts", out var listed) || listed.ValueKind != JsonValueKind.Object) return (prompts, unreadable);
        foreach (var prompt in listed.EnumerateObject())
            if (prompt.Value.ValueKind == JsonValueKind.Object
                && prompt.Value.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                && prompt.Value.TryGetProperty("sha256", out var sha256) && sha256.ValueKind == JsonValueKind.String
                && prompt.Value.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt32(out var bytes))
                prompts[prompt.Name] = new BrainPromptIndexEntry(path.GetString()!, sha256.GetString()!, bytes);
            else unreadable.Add(prompt.Name);
        return (prompts, unreadable);
    }

    private static BrainFlowIndexEntry Entry(string flowId, JsonProperty version)
    {
        var v = version.Value;
        var requires = v.GetProperty("requires").EnumerateObject()
            .ToDictionary(r => r.Name, r => r.Value.ValueKind == JsonValueKind.String ? r.Value.GetString() : null, StringComparer.Ordinal);
        return new BrainFlowIndexEntry(flowId, FlowSemVer.Parse(version.Name), v.GetProperty("path").GetString()!,
            v.GetProperty("sha256").GetString()!, v.GetProperty("size").GetInt32(), requires)
        {
            Calls = v.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Object
                ? BrainFlowIndexEntry.ReadCalls(JsonObject.Create(calls))
                : new Dictionary<string, FlowSemVer>(),
        };
    }

    private static bool Verifies(JsonElement signature, byte[] payload, IReadOnlyDictionary<string, string> keys)
    {
        if (!keys.TryGetValue(signature.GetProperty("key_id").GetString() ?? string.Empty, out var key)) return false;
        var publicKey = StoreText.DecodeBase64Url(key);
        var sig = StoreText.DecodeBase64Url(signature.GetProperty("sig").GetString());
        if (publicKey is not { Length: 32 } || sig is not { Length: 64 }) return false;
        var verifier = new Ed25519Signer();
        verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKey, 0));
        verifier.BlockUpdate(s_signedPrefix, 0, s_signedPrefix.Length);
        verifier.BlockUpdate(payload, 0, payload.Length);
        return verifier.VerifySignature(sig);
    }
}
