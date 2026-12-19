using Microsoft.Extensions.Options;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Tasks;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Status;

public static class StatusServiceCollectionExtensions
{
    /// <summary>
    /// Registers the D15-26 <c>status-answer</c> job and its three tenant-scoped readers. Scoped,
    /// because the readers sit on scoped projections. <see cref="TaskInboxProjection"/> and
    /// <see cref="ChatHistoryProjection"/> must be registered by the caller (chat registers both).
    /// </summary>
    public static IServiceCollection AddStatusAnswerJob(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The customer dashboard base (Dashboard:CustomerUrl, the key every emailed link uses), only when the operator
        // set it (never the admin-port Dashboard:Url default): with none, links are rooted dashboard paths that work on any dashboard host.
        services.Configure<StatusAnswerOptions>(o =>
            o.DashboardBaseUrl = DashboardUrls.ConfiguredCustomerUrl(configuration));

        // One window per process, shared by every request.
        services.AddSingleton<IStatusAnswerThrottle>(_ => new StatusAnswerThrottle());

        services.AddScoped<IStatusSourceReader, EventStoreStatusReader>();
        services.AddScoped<IStatusSourceReader, TaskBoardStatusReader>();
        services.AddScoped<IStatusSourceReader, ThreadHistoryStatusReader>();
        // A factory, so DI never has to pick between constructors (the test hooks are test-only).
        services.AddScoped<IStatusAnswerJob>(sp => new StatusAnswerJob(
            sp.GetServices<IStatusSourceReader>(),
            sp.GetRequiredService<IEventRepository>(),
            sp.GetRequiredService<IOptions<StatusAnswerOptions>>(),
            sp.GetRequiredService<ILogger<StatusAnswerJob>>()));
        return services;
    }
}
