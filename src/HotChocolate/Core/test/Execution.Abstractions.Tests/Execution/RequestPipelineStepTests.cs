namespace HotChocolate.Execution;

public sealed class RequestPipelineStepTests
{
    [Fact]
    public void FromDelegate_Should_ReturnStep_When_DelegateIsDelegateOfStep()
    {
        // arrange
        var step = new RecordingStep();

        // act
        var result = RequestPipelineStep.FromDelegate(step.Delegate);

        // assert
        Assert.Same(step, result);
    }

    [Fact]
    public async Task FromDelegate_Should_CallDelegate_When_DelegateIsNotBoundToStep()
    {
        // arrange
        var step = new RecordingStep();
        RequestDelegate wrapper = context =>
        {
            step.Calls.Add("wrapper");
            return step.Delegate(context);
        };

        // act
        await RequestPipelineStep.FromDelegate(wrapper).InvokeAsync(new PooledRequestContext());

        // assert
        Assert.Equal(["wrapper", "step"], step.Calls);
    }

    [Fact]
    public async Task FromDelegate_Should_CallDelegate_When_OtherMethodIsBoundToStep()
    {
        // arrange
        var step = new RecordingStep();
        RequestDelegate bound = step.RecordAndInvokeAsync;

        // act
        await RequestPipelineStep.FromDelegate(bound).InvokeAsync(new PooledRequestContext());

        // assert
        Assert.Same(step, bound.Target);
        Assert.Equal(["bound", "step"], step.Calls);
    }

    [Fact]
    public async Task FromDelegate_Should_CallAllTargets_When_DelegateIsCombinedWithDelegateOfStep()
    {
        // arrange
        var step = new RecordingStep();
        RequestDelegate first = _ =>
        {
            step.Calls.Add("first");
            return default;
        };

        // act
        await RequestPipelineStep
            .FromDelegate(first + step.Delegate)
            .InvokeAsync(new PooledRequestContext());

        // assert
        Assert.Equal(["first", "step"], step.Calls);
    }

    [Fact]
    public void InvokeAsync_Should_Throw_When_WrappedDelegateThrowsAtOnce()
    {
        // arrange
        var expected = new InvalidOperationException("The delegate failed.");
        var step = RequestPipelineStep.FromDelegate(_ => throw expected);

        void Act() => _ = step.InvokeAsync(new PooledRequestContext());

        // act
        var exception = Record.Exception(Act);

        // assert
        Assert.Same(expected, exception);
    }

    [Fact]
    public async Task InvokeAsync_Should_ReturnFaultedTask_When_WrappedDelegateReturnsFaultedTask()
    {
        // arrange
        var expected = new InvalidOperationException("The delegate failed.");
        var step = RequestPipelineStep.FromDelegate(_ => ValueTask.FromException(expected));

        // act
        var task = step.InvokeAsync(new PooledRequestContext()).AsTask();

        // assert
        Assert.True(task.IsFaulted);
        Assert.Same(expected, await Record.ExceptionAsync(() => task));
    }
}

file sealed class RecordingStep : RequestPipelineStep
{
    public List<string> Calls { get; } = [];

    public override ValueTask InvokeAsync(RequestContext context)
    {
        Calls.Add("step");
        return default;
    }
}

file static class RecordingStepExtensions
{
    public static ValueTask RecordAndInvokeAsync(this RecordingStep step, RequestContext context)
    {
        step.Calls.Add("bound");
        return step.InvokeAsync(context);
    }
}
