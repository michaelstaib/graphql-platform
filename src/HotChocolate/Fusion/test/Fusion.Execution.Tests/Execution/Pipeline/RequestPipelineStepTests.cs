using HotChocolate.Execution;
using HotChocolate.Fusion.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion.Execution.Pipeline;

public sealed class RequestPipelineStepTests : FusionTestBase
{
    private const string SchemaText =
        """
        type Query {
            field: String
        }
        """;

    [Fact]
    public async Task ExecuteAsync_Should_CallCustomMiddlewareOnceInOrder_When_BetweenBuiltInSteps()
    {
        // arrange
        var calls = new List<string>();
        await using var services = CreateServices(
            builder => builder
                .UseRequest(
                    Record("exception", calls),
                    before: WellKnownRequestMiddleware.ExceptionMiddleware,
                    allowMultiple: true)
                .UseRequest(
                    Record("parser", calls),
                    before: WellKnownRequestMiddleware.DocumentParserMiddleware,
                    allowMultiple: true)
                .UseRequest(
                    Record("execution", calls),
                    before: WellKnownRequestMiddleware.OperationExecutionMiddleware,
                    allowMultiple: true)
                .UseRequest(
                    Record("end", calls),
                    after: WellKnownRequestMiddleware.OperationExecutionMiddleware,
                    allowMultiple: true));
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(
            [
                "before exception",
                "before parser",
                "before execution",
                "before end",
                "after end",
                "after execution",
                "after parser",
                "after exception"
            ],
            calls);
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "__typename": "Query"
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_CallLaterStepTwiceInOrder_When_MiddlewareAwaitsNextTwice()
    {
        // arrange
        // the built-in step between the two custom middlewares only forwards the request
        var calls = new List<string>();
        await using var services = CreateServices(
            builder => builder
                .UseRequest(
                    (_, next) => async context =>
                    {
                        calls.Add("before first");
                        await next(context);
                        calls.Add("before second");
                        await next(context);
                        calls.Add("after second");
                    },
                    before: WellKnownRequestMiddleware.SkipWarmupExecutionMiddleware,
                    allowMultiple: true)
                .UseRequest(
                    (_, _) => async context =>
                    {
                        calls.Add("later step started");
                        await Task.Yield();
                        context.Result = OperationResult.FromError(
                            ErrorBuilder.New().SetMessage("The later step ran.").Build());
                        calls.Add("later step ended");
                    },
                    after: WellKnownRequestMiddleware.SkipWarmupExecutionMiddleware,
                    allowMultiple: true));
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(
            [
                "before first",
                "later step started",
                "later step ended",
                "before second",
                "later step started",
                "later step ended",
                "after second"
            ],
            calls);
    }

    [Fact]
    public async Task ExecuteAsync_Should_CallWrapper_When_BuiltInStepIsReplacedByItsWrapper()
    {
        // arrange
        var calls = new List<string>();
        var timeout = FusionMiddleware.Timeout;
        var wrapper = new RequestMiddlewareConfiguration(
            (factoryContext, next) => Record("timeout", calls)(
                factoryContext,
                timeout.Middleware(factoryContext, next)),
            timeout.Key);
        await using var services = CreateServices(
            builder => builder.UseRequest(
                wrapper,
                after: WellKnownRequestMiddleware.TimeoutMiddleware,
                allowMultiple: true));
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(["before timeout", "after timeout"], calls);
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "__typename": "Query"
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_CallCustomDelegate_When_ItIsBoundToBuiltInStep()
    {
        // arrange
        await using var services = CreateServices(
            builder => builder.UseRequest(
                (_, next) => ((RequestPipelineStep)next.Target!).RefuseAsync,
                before: WellKnownRequestMiddleware.DocumentParserMiddleware,
                allowMultiple: true));
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            TestContext.Current.CancellationToken);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Refused before DocumentParserMiddleware."
                }
              ]
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReleaseGateAndEndTimeout_When_LaterStepThrows()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var tokens = new TokenProbe();
        await using var services = CreateFailingServices(
            gate,
            tokens,
            async _ =>
            {
                await Task.Yield();
                throw new GraphQLException("The later step failed.");
            });
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.True(await IsSlotFreeAsync(gate));
        Assert.NotEqual(tokens.Outer, tokens.Inner);
        Assert.Equal(tokens.Outer, tokens.OuterAfterNext);
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "The later step failed."
                }
              ]
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReleaseGateAndEndTimeout_When_RequestIsCanceledInLaterStep()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var tokens = new TokenProbe();
        using var requestAborted = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        await using var services = CreateFailingServices(
            gate,
            tokens,
            async context =>
            {
                await requestAborted.CancelAsync();
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            });
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ __typename }",
            requestAborted.Token);

        // assert
        Assert.True(await IsSlotFreeAsync(gate));
        Assert.NotEqual(tokens.Outer, tokens.Inner);
        Assert.Equal(tokens.Outer, tokens.OuterAfterNext);
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "The GraphQL request execution was canceled.",
                  "extensions": {
                    "code": "HC0049"
                  }
                }
              ]
            }
            """);
    }

    private static RequestMiddleware Record(string name, List<string> calls)
        => (_, next) => async context =>
        {
            calls.Add($"before {name}");
            await next(context);
            calls.Add($"after {name}");
        };

    /// <summary>
    /// Tells whether the gate has a free slot. The slot or the place in the queue that the probe
    /// takes is given back before the method returns.
    /// </summary>
    private static async Task<bool> IsSlotFreeAsync(ExecutionConcurrencyGate gate)
    {
        using var cts = new CancellationTokenSource();
        var wait = gate.WaitAsync(cts.Token).AsTask();
        var isFree = wait.IsCompletedSuccessfully;
        await cts.CancelAsync();

        try
        {
            await wait;
            gate.Release();
        }
        catch (OperationCanceledException)
        {
            // the probe left the queue without a slot.
        }

        return isFree;
    }

    private static ServiceProvider CreateFailingServices(
        ExecutionConcurrencyGate gate,
        TokenProbe tokens,
        RequestDelegate laterStep)
        => CreateServices(
            builder => builder
                .ConfigureSchemaServices((_, s) => s.AddSingleton(gate))
                .UseRequest(
                    (_, next) => context => tokens.ObserveOuterAsync(context, next),
                    before: WellKnownRequestMiddleware.TimeoutMiddleware,
                    allowMultiple: true)
                .UseRequest(
                    (_, _) => context =>
                    {
                        tokens.Inner = context.RequestAborted;
                        return laterStep(context);
                    },
                    before: WellKnownRequestMiddleware.OperationExecutionMiddleware,
                    allowMultiple: true));

    private static ServiceProvider CreateServices(Action<IFusionGatewayBuilder> configure)
    {
        var builder = new ServiceCollection()
            .AddHttpClient()
            .AddGraphQLGateway()
            .AddInMemoryConfiguration(ComposeSchemaDocument(SchemaText));

        configure(builder);

        return builder.Services.BuildServiceProvider();
    }

    private sealed class TokenProbe
    {
        public CancellationToken Outer { get; private set; }

        public CancellationToken Inner { get; set; }

        public CancellationToken OuterAfterNext { get; private set; }

        public async ValueTask ObserveOuterAsync(RequestContext context, RequestDelegate next)
        {
            Outer = context.RequestAborted;

            try
            {
                await next(context);
            }
            finally
            {
                OuterAfterNext = context.RequestAborted;
            }
        }
    }
}

file static class RequestPipelineStepExtensions
{
    public static ValueTask RefuseAsync(this RequestPipelineStep step, RequestContext context)
    {
        context.Result = OperationResult.FromError(
            ErrorBuilder.New().SetMessage($"Refused before {step.GetType().Name}.").Build());
        return default;
    }
}
