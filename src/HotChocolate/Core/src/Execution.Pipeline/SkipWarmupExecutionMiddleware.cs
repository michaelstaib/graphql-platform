namespace HotChocolate.Execution.Pipeline;

internal sealed class SkipWarmupExecutionMiddleware(RequestDelegate next) : RequestPipelineStep
{
    private readonly RequestPipelineStep _next = FromDelegate(next);

    public override ValueTask InvokeAsync(RequestContext context)
    {
        if (context.IsWarmupRequest())
        {
            context.Result = new WarmupExecutionResult();
            return default;
        }

        return _next.InvokeAsync(context);
    }

    public static RequestMiddlewareConfiguration Create()
        => new RequestMiddlewareConfiguration(
            (_, next) =>
            {
                var middleware = new SkipWarmupExecutionMiddleware(next);
                return middleware.Delegate;
            },
            WellKnownRequestMiddleware.SkipWarmupExecutionMiddleware);
}
