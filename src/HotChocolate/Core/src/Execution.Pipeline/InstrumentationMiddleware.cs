using HotChocolate.Execution.Instrumentation;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Execution.Pipeline;

internal sealed class InstrumentationMiddleware : RequestPipelineStep
{
    private readonly RequestPipelineStep _next;
    private readonly ICoreExecutionDiagnosticEvents _diagnosticEvents;

    private InstrumentationMiddleware(
        RequestDelegate next,
        ICoreExecutionDiagnosticEvents diagnosticEvents)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(diagnosticEvents);

        _next = FromDelegate(next);
        _diagnosticEvents = diagnosticEvents;
    }

    public override async ValueTask InvokeAsync(RequestContext context)
    {
        using (_diagnosticEvents.ExecuteRequest(context))
        {
            await _next.InvokeAsync(context).ConfigureAwait(false);
        }
    }

    public static RequestMiddlewareConfiguration Create()
        => new RequestMiddlewareConfiguration(
            (core, next) =>
            {
                var diagnosticEvents = core.SchemaServices.GetRequiredService<ICoreExecutionDiagnosticEvents>();

                if (diagnosticEvents is INoopExecutionDiagnosticEvents)
                {
                    // No listener observes the request scope, so the middleware is skipped.
                    return next;
                }

                var middleware = new InstrumentationMiddleware(next, diagnosticEvents);
                return middleware.Delegate;
            },
            WellKnownRequestMiddleware.InstrumentationMiddleware);
}
