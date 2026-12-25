namespace HotChocolate.Execution;

/// <summary>
/// Represents a step of the request pipeline that the previous step can call without a delegate.
/// </summary>
internal abstract class RequestPipelineStep
{
    protected RequestPipelineStep()
    {
        Delegate = InvokeAsync;
    }

    /// <summary>
    /// Gets the delegate that stands for this step in a request pipeline.
    /// </summary>
    public RequestDelegate Delegate { get; }

    /// <summary>
    /// Processes a GraphQL request.
    /// </summary>
    /// <param name="context">
    /// The <see cref="RequestContext"/> for the request.
    /// </param>
    /// <returns>
    /// A task that represents the completion of request processing.
    /// </returns>
    public abstract ValueTask InvokeAsync(RequestContext context);

    /// <summary>
    /// Gets the step whose <see cref="Delegate"/> is the same instance as
    /// <paramref name="requestDelegate"/>, or a new step that calls the delegate.
    /// </summary>
    public static RequestPipelineStep FromDelegate(RequestDelegate requestDelegate)
        => requestDelegate.Target is RequestPipelineStep step
            && ReferenceEquals(step.Delegate, requestDelegate)
                ? step
                : new DelegateStep(requestDelegate);

    private sealed class DelegateStep(RequestDelegate requestDelegate) : RequestPipelineStep
    {
        public override ValueTask InvokeAsync(RequestContext context)
            => requestDelegate(context);
    }
}
