using System.Text.Json;

namespace Tamma.Activities.ADL;

/// <summary>
/// The installation settings the ADL loop applies (Story 18-4 AC5), as
/// <c>GET /api/engine/installation-settings?repo=</c> returns them.
/// </summary>
public sealed record RunSettings
{
    public static RunSettings Default { get; } = new();

    /// <summary>Base branch for runs; null keeps the loop's own (<c>main</c> by default).</summary>
    public string? DefaultBranch { get; init; }

    /// <summary>False stops the loop from picking up issues on its own.</summary>
    public bool AutoRun { get; init; } = true;

    /// <summary>Labels that mark an issue for the loop; empty keeps the loop's own.</summary>
    public string[] TriggerLabels { get; init; } = [];
}

/// <summary>Result of one settings read. Never throws.</summary>
public sealed record RunSettingsResult(RunSettings? Settings, string? Error)
{
    public static RunSettingsResult Ok(RunSettings settings) => new(settings, null);
    public static RunSettingsResult Fail(string error) => new(null, error);
}

/// <summary>Reads the installation settings of a repository. A seam so selection is testable without HTTP.</summary>
public interface IRunSettingsClient
{
    Task<RunSettingsResult> GetAsync(string repository, CancellationToken ct = default);
}

/// <summary>Default <see cref="IRunSettingsClient"/> over the engine callback endpoint.</summary>
public sealed class HttpRunSettingsClient : IRunSettingsClient
{
    private static readonly JsonSerializerOptions s_json = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public HttpRunSettingsClient(HttpClient http, string callbackUrl)
    {
        _http = http;
        _baseUrl = callbackUrl.TrimEnd('/');
    }

    public async Task<RunSettingsResult> GetAsync(string repository, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(
                $"{_baseUrl}/api/engine/installation-settings?repo={Uri.EscapeDataString(repository)}", ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return RunSettingsResult.Fail($"settings read failed with HTTP {(int)response.StatusCode}");
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var settings = JsonSerializer.Deserialize<RunSettings>(json, s_json) ?? RunSettings.Default;
            return RunSettingsResult.Ok(settings with { TriggerLabels = settings.TriggerLabels ?? [] });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return RunSettingsResult.Fail($"settings read failed: {ex.Message}");
        }
    }
}
