using System.Text.Json;
using Tamma.Core.Text;

namespace Tamma.Api.Services.Providers;

/// <summary>Reads a model provider's HTTP response without letting its text out. The rules are in <see cref="ProviderCallError"/>.</summary>
public static class ProviderResponse
{
    /// <summary>Read a failed response and drop its body.</summary>
    public static async Task<ProviderCallError> ReadErrorAsync(
        HttpResponseMessage response, string provider, CancellationToken ct = default)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ProviderCallError.Read(provider, (int)response.StatusCode, body,
            name => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// The reply as JSON. A reply that is not JSON throws an <see cref="InvalidDataException"/>
    /// with the status only: the JSON reader's own exception quotes the text it stopped at, so it
    /// is neither passed on nor kept as the inner exception.
    /// </summary>
    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement? json = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            json = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Thrown below, outside the catch, without this exception.
        }
        return json ?? throw new InvalidDataException(
            $"The provider answered HTTP {(int)response.StatusCode} with a reply that is not JSON.");
    }
}
