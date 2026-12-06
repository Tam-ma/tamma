using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;

namespace Tamma.Activities.LlmCall;

/// <summary>
/// For a reviewer's call (an author provider to avoid), reads the providers the tenant can call, so
/// the reviewer can pick one the role's chain does not name (port of Desktop #503). Sets null — keep
/// the role's chain — for any other call, or when the API cannot say.
/// </summary>
public class ReadUsableProvidersActivity : CodeActivity
{
    public Input<string> AvoidProvider { get; set; } = new("");
    public Input<string> TenantId { get; set; } = new("");
    public Output<List<string>?> Result { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        List<string>? usable = null;
        if (!string.IsNullOrWhiteSpace(AvoidProvider.Get(context)))
        {
            var api = context.GetService<TammaApiClient>();
            if (api is not null)
                usable = (await api.GetUsableProvidersAsync(TenantId.Get(context), context.CancellationToken).ConfigureAwait(false))?.ToList();
        }
        context.Set(Result, usable);
    }
}
