using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Execution.Pipeline;

internal sealed class ConcurrencyGateMiddleware : RequestPipelineStep
{
    private readonly RequestPipelineStep _next;
    private readonly ExecutionConcurrencyGate _gate;

    private ConcurrencyGateMiddleware(
        RequestDelegate next,
        ExecutionConcurrencyGate gate)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(gate);

        _next = FromDelegate(next);
        _gate = gate;
    }

    public override async ValueTask InvokeAsync(RequestContext context)
    {
        // Delegates to the schema-wide execution concurrency gate; see
        // ExecutionConcurrencyGate for ordering and timeout semantics.
        await _gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);

        try
        {
            await _next.InvokeAsync(context).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static RequestMiddlewareConfiguration Create()
        => new RequestMiddlewareConfiguration(
            (factoryContext, next) =>
            {
                var gate = factoryContext.SchemaServices.GetService<ExecutionConcurrencyGate>();

                if (gate is null or { IsEnabled: false })
                {
                    // No gate is configured — skip the middleware entirely so there is
                    // no per-request overhead on the hot path.
                    return next;
                }

                var middleware = new ConcurrencyGateMiddleware(next, gate);
                return middleware.Delegate;
            },
            WellKnownRequestMiddleware.ConcurrencyGateMiddleware);
}
