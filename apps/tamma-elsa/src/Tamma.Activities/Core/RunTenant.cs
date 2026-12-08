using Elsa.Workflows;
using Elsa.Workflows.Pipelines.ActivityExecution;
using Elsa.Workflows.Pipelines.WorkflowExecution;
using Serilog.Context;

namespace Tamma.Activities.Core;

/// <summary>
/// The tenant a workflow run belongs to, for logging (#284 log explorer). Every log line written
/// while a tenant's workflow runs carries a <c>tenantId</c> property (<see cref="LogProperty"/>,
/// the same name <c>TenantContextMiddleware</c> stamps on API request lines), so the line shows up
/// in that tenant's <c>/logs</c>. Lines written outside a tenant run (startup, platform tasks) get
/// no tenant and stay hidden from every tenant.
///
/// <para>The run's tenant, first match wins: the brain-cell tenant property, the <c>TenantId</c>
/// (or legacy <c>AccountId</c>) workflow variable, the run's <c>tenantId</c> input, then the tenant
/// a parent run handed down (<see cref="PropertyKey"/>, copied by
/// <see cref="CorrelationPropagatingWorkflowDispatcher"/>).</para>
/// </summary>
public static class RunTenant
{
    /// <summary>The log property name. Must match <c>TenantContextMiddleware.TenantLogProperty</c>.</summary>
    public const string LogProperty = "tenantId";

    /// <summary>The workflow property that carries the tenant of the run that started a sub-workflow.</summary>
    public const string PropertyKey = "tamma:run:tenant";

    private static readonly AsyncLocal<Guid?> Ambient = new();

    /// <summary>The current run's tenant, or null outside a tenant run.</summary>
    public static Guid? Current => Ambient.Value;

    /// <summary>The run's tenant at the workflow level (before any activity has set a variable).</summary>
    public static Guid? Resolve(WorkflowExecutionContext context)
        => EventPersistenceMiddleware.CellTenant(context.Properties)
           ?? FromInput(context.Input)
           ?? FromProperty(context.Properties);

    /// <summary>The run's tenant while an activity runs.</summary>
    public static Guid? Resolve(ActivityExecutionContext context)
        => EventPersistenceMiddleware.ResolveTenantIdFor(context)
           ?? FromInput(context.WorkflowExecutionContext.Input)
           ?? FromProperty(context.WorkflowExecutionContext.Properties);

    /// <summary>
    /// Run <paramref name="body"/> with <paramref name="tenant"/> as the ambient tenant and on every
    /// log line. A null tenant leaves the surrounding values as they are.
    /// </summary>
    public static async ValueTask WithAsync(Guid? tenant, Func<ValueTask> body)
    {
        if (tenant is not Guid id)
        {
            await body().ConfigureAwait(false);
            return;
        }

        var previous = Ambient.Value;
        Ambient.Value = id;
        try
        {
            using (LogContext.PushProperty(LogProperty, id.ToString("D")))
                await body().ConfigureAwait(false);
        }
        finally
        {
            Ambient.Value = previous;
        }
    }

    private static Guid? FromInput(IDictionary<string, object> input)
        => input.TryGetValue("tenantId", out var raw) || input.TryGetValue("TenantId", out raw)
            ? EventPersistenceMiddleware.CoerceTenantId(raw)
            : null;

    private static Guid? FromProperty(IDictionary<string, object> properties)
        => properties.TryGetValue(PropertyKey, out var raw) ? EventPersistenceMiddleware.CoerceTenantId(raw) : null;
}

/// <summary>
/// Puts the run's tenant on every log line of a workflow execution (<see cref="RunTenant"/>).
/// Inserted at the FRONT of the workflow pipeline so it covers the activity scheduler.
/// </summary>
public static class RunTenantWorkflowMiddleware
{
    public static Func<WorkflowMiddlewareDelegate, WorkflowMiddlewareDelegate> Create() =>
        next => async context =>
            await RunTenant.WithAsync(RunTenant.Resolve(context), async () => await next(context).ConfigureAwait(false))
                .ConfigureAwait(false);
}

/// <summary>
/// Puts the run's tenant on every log line of an activity execution (<see cref="RunTenant"/>).
/// The outermost activity middleware: an activity can set the <c>TenantId</c> variable, so each
/// activity re-reads it, and a background activity runs outside its workflow's execution.
/// </summary>
public static class RunTenantActivityMiddleware
{
    public static Func<ActivityMiddlewareDelegate, ActivityMiddlewareDelegate> Create() =>
        next => async context =>
            await RunTenant.WithAsync(RunTenant.Resolve(context), async () => await next(context).ConfigureAwait(false))
                .ConfigureAwait(false);
}
