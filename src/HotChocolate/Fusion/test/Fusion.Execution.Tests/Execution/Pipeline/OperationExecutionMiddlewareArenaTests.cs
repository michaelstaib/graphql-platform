using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Fusion.Configuration;
using HotChocolate.Fusion.Diagnostics;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Policies;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion.Execution.Pipeline;

public sealed class OperationExecutionMiddlewareArenaTests : FusionTestBase
{
    private const string SchemaText =
        """
        type Query {
            field: String
            other: String
        }

        type Subscription {
            changed: String
        }
        """;

    private const string Data = """{ "field": "a", "other": "b" }""";

    [Fact]
    public async Task InvokeAsync_Should_AttachArenaAfterAdmission_When_RequestIsQueued()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var probe = new ArenaProbe();
        await using var services = CreateQueueingServices(gate, probe);
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: cancellationToken);
        await gate.WaitAsync(cancellationToken);

        // act
        var execution = executor.ExecuteAsync("{ field }", cancellationToken);
        await probe.Queued.WaitAsync(cancellationToken);
        gate.Release();
        await using var result = await execution;

        // assert
        Assert.Equal(["queued: False", "executing: True", "left: True"], probe.Observations);
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "field": "a"
              }
            }
            """);
    }

    [Fact]
    public async Task InvokeAsync_Should_NotAttachArena_When_RequestIsCanceledInQueue()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var probe = new ArenaProbe();
        await using var services = CreateQueueingServices(gate, probe);
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: cancellationToken);
        using var requestAborted =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await gate.WaitAsync(cancellationToken);

        // act
        var execution = executor.ExecuteAsync("{ field }", requestAborted.Token);
        await probe.Queued.WaitAsync(cancellationToken);
        await requestAborted.CancelAsync();
        await using var result = await execution;

        // assert
        Assert.Equal(["queued: False", "left: False"], probe.Observations);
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

    [Fact]
    public async Task InvokeAsync_Should_NotAttachArena_When_ValidationRefusesRequest()
    {
        // arrange
        var probe = new ArenaProbe();
        await using var services = CreateServices(
            probe,
            builder => builder.UseRequest(
                (_, next) => async context =>
                {
                    await next(context);
                    probe.Observe("refused", context);
                },
                before: WellKnownRequestMiddleware.DocumentValidationMiddleware,
                allowMultiple: true));
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ unknown }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.Single(result.ExpectOperationResult().Errors);
        Assert.Equal(["refused: False"], probe.Observations);
    }

    [Fact]
    public async Task InvokeAsync_Should_HandArenaToResult_When_VariablesAreBatched()
    {
        // arrange
        var probe = new ArenaProbe();
        await using var services = CreateServices(probe);
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);
        using var request = OperationRequestBuilder.New()
            .SetDocument("query($skip: Boolean!) { field other @skip(if: $skip) }")
            .SetVariableValues("""[{ "skip": true }, { "skip": false }]""")
            .Build();

        // act
        var result = await executor.ExecuteAsync(request, TestContext.Current.CancellationToken);
        var arena = probe.Arena!;
        var sealedWithResult = arena.IsSealed;
        var resultCount = Assert.IsType<OperationResultBatch>(result).Results.Count;
        await result.DisposeAsync();

        // assert
        Assert.Equal(2, resultCount);
        Assert.True(sealedWithResult);
        Assert.True(arena.IsDisposed);
    }

    [Fact]
    public async Task InvokeAsync_Should_KeepArenaOpenUntilResultIsDisposed_When_ResultIsDeferred()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var probe = new ArenaProbe();
        await using var services = CreateServices(probe);
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: cancellationToken);

        // act
        var result = await executor.ExecuteAsync(
            "{ field ... @defer { other } }",
            cancellationToken);
        var arena = probe.Arena!;
        var sealedWithResult = arena.IsSealed;
        var payloadCount = 0;

        await foreach (var payload in result
            .ExpectResponseStream()
            .ReadResultsAsync()
            .WithCancellation(cancellationToken))
        {
            await payload.DisposeAsync();
            payloadCount++;
        }

        var disposedWithPayloads = arena.IsDisposed;
        await result.DisposeAsync();

        // assert
        Assert.Equal(2, payloadCount);
        Assert.False(sealedWithResult);
        Assert.False(disposedWithPayloads);
        Assert.True(arena.IsDisposed);
    }

    [Fact]
    public async Task InvokeAsync_Should_HandArenaToResult_When_OperationIsSubscription()
    {
        // arrange
        var probe = new ArenaProbe();
        await using var services = CreateServices(probe);
        var executor = await services.GetRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        // act
        var result = await executor.ExecuteAsync(
            "subscription { changed }",
            TestContext.Current.CancellationToken);
        var arena = probe.Arena!;
        var sealedWithResult = arena.IsSealed;
        await result.DisposeAsync();

        // assert
        Assert.Equal(ExecutionResultKind.SubscriptionResult, result.Kind);
        Assert.True(sealedWithResult);
        Assert.True(arena.IsDisposed);
    }

    private static ServiceProvider CreateQueueingServices(
        ExecutionConcurrencyGate gate,
        ArenaProbe probe)
        => CreateServices(
            probe,
            builder => builder
                .ConfigureSchemaServices((_, s) => s.AddSingleton(gate))
                .UseRequest(
                    (_, next) => context => probe.ObserveQueueAsync(context, next),
                    before: WellKnownRequestMiddleware.ConcurrencyGateMiddleware,
                    allowMultiple: true));

    private static ServiceProvider CreateServices(
        ArenaProbe probe,
        Action<IFusionGatewayBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddHttpClient();
        services.AddSingleton<ISourceSchemaClientFactory>(
            new PolicyTestClientFactory(new PolicyTestClient(Data)));

        var builder = services
            .AddGraphQLGateway()
            .AddDiagnosticEventListener(_ => probe)
            .AddInMemoryConfiguration(ComposeSchemaDocument(SchemaText));

        FusionSetupUtilities.Configure(
            builder,
            setup => setup.ClientConfigurationModifiers.Add(
                _ => new PolicyTestClientConfiguration("a")));

        configure?.Invoke(builder);

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Records at which stages a request has an arena, and the arena its plan runs with.
    /// </summary>
    private sealed class ArenaProbe : FusionExecutionDiagnosticEventListener
    {
        private readonly TaskCompletionSource _queued =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Queued => _queued.Task;

        public List<string> Observations { get; } = [];

        public MemoryArena? Arena { get; private set; }

        public void Observe(string stage, RequestContext context)
            => Observations.Add($"{stage}: {context.Memory is not null}");

        public async ValueTask ObserveQueueAsync(RequestContext context, RequestDelegate next)
        {
            // the call returns once the request waits at the gate.
            var execution = next(context);
            Observe("queued", context);
            _queued.SetResult();

            try
            {
                await execution;
            }
            finally
            {
                Observe("left", context);
            }
        }

        public override IDisposable ExecuteOperation(RequestContext context)
        {
            Arena = context.Memory;
            Observe("executing", context);
            return EmptyScope;
        }
    }
}
