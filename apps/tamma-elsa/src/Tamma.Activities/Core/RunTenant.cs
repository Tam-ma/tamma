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

    /// <summary>The workflow property that keeps the run's tenant across resumes; the dispatcher also
    /// copies it onto a sub-workflow that has no tenantId input of its own.</summary>
    public const string PropertyKey = "tamma:run:tenant";

    private static readonly AsyncLocal<Guid?> Ambient = new();

    /// <summary>The current run's tenant, or null outside a tenant run.</summary>
    public static Guid? Current => Ambient.Value;

    /// <summary>
    /// The run's tenant at the workflow level (before any activity has set a variable). A tenant
    /// found from the run's own sources is kept on the workflow (<see cref="PropertyKey"/>), so a
    /// resume whose input has no tenant still has it.
    /// </summary>
    public static Guid? Resolve(WorkflowExecutionContext context)
        => Remember(context.Properties,
            EventPersistenceMiddleware.CellTenant(context.Properties) ?? FromInput(context.Input));

    /// <summary>The run's tenant while an activity runs (kept on the workflow like <see cref="Resolve(WorkflowExecutionContext)"/>).</summary>
    public static Guid? Resolve(ActivityExecutionContext context)
        => Remember(context.WorkflowExecutionContext.Properties,
            EventPersistenceMiddleware.ResolveTenantIdFor(context) ?? FromInput(context.WorkflowExecutionContext.Input));

    /// <summary>The tenant id in a workflow input (<c>tenantId</c>), or null.</summary>
    public static Guid? FromInput(IDictionary<string, object>? input)
        => input is not null && (input.TryGetValue("tenantId", out var raw) || input.TryGetValue("TenantId", out raw))
            ? EventPersistenceMiddleware.CoerceTenantId(raw)
            : null;

    private static Guid? Remember(IDictionary<string, object> properties, Guid? found)
    {
        if (found is Guid id)
        {
            properties[PropertyKey] = id.ToString("D");
            return id;
        }
        return FromProperty(properties);
    }

    /// <summary>
    /// Run <paramref name="body"/> with <paramref name="tenant"/> as the ambient tenant and on every
    /// log line. A null tenant clears an outer tenant for the body, so a no-tenant run started
    /// from inside a tenant's run does not write lines under that tenant.
    /// </summary>
    public static async ValueTask WithAsync(Guid? tenant, Func<ValueTask> body)
    {
        var previous = Ambient.Value;
        if (tenant is null && previous is null)
        {
            await body().ConfigureAwait(false);
            return;
        }

        Ambient.Value = tenant;
        try
        {
            // A null value shadows an outer tenantId (Serilog adds the innermost value), and a
            // null field matches no tenant's search.
            using (LogContext.PushProperty(LogProperty, tenant?.ToString("D")))
                await body().ConfigureAwait(false);
        }
        finally
        {
            Ambient.Value = previous;
        }
    }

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
