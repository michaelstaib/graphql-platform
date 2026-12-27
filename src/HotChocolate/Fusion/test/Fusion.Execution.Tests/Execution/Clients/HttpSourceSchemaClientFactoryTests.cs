using System.Diagnostics;
using System.Text;
using HotChocolate.Features;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Transport.Http;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace HotChocolate.Fusion.Execution.Clients;

public sealed class HttpSourceSchemaClientFactoryTests : SourceSchemaClientTestBase
{
    private const string Answer = """{"data":{"field":"a"}}""";

    [Theory]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, true)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching | SourceSchemaClientCapabilities.VariableBatching, true)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching | SourceSchemaClientCapabilities.RequestBatching, true)]
    [InlineData(
        SourceSchemaClientCapabilities.AliasBatching
        | SourceSchemaClientCapabilities.VariableBatching
        | SourceSchemaClientCapabilities.RequestBatching,
        false)]
    [InlineData(SourceSchemaClientCapabilities.VariableBatching | SourceSchemaClientCapabilities.RequestBatching, false)]
    public void GetAliasBatchQueryCache_Should_ReturnACache_When_ClientsCanSendAliasBatchedRequests(
        SourceSchemaClientCapabilities capabilities,
        bool expected)
    {
        // arrange
        using var factory = new HttpSourceSchemaClientFactory(new HttpClientFactory(), null);
        var configuration = CreateConfiguration(capabilities);

        // act
        var cache = factory.GetAliasBatchQueryCache(configuration);

        // assert
        Assert.Equal(expected, cache is not null);
    }

    [Fact]
    public void GetAliasBatchQueryCache_Should_ReturnOneCachePerConfiguration_When_CalledAgain()
    {
        // arrange
        using var factory = new HttpSourceSchemaClientFactory(new HttpClientFactory(), null);
        var configuration = CreateConfiguration(SourceSchemaClientCapabilities.AliasBatching);
        var otherConfiguration = CreateConfiguration(SourceSchemaClientCapabilities.AliasBatching);

        // act
        var first = factory.GetAliasBatchQueryCache(configuration);
        var second = factory.GetAliasBatchQueryCache(configuration);
        var other = factory.GetAliasBatchQueryCache(otherConfiguration);

        // assert
        Assert.Same(first, second);
        Assert.NotSame(first, other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryGetSharedClient_Should_CompleteRequests_When_OptionsChangeOrFactoryIsDisposed(
        bool disposeFactory)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowAnswer = new ManualResetEventSlim(false);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            received.TrySetResult();
            allowAnswer.Wait(TimeSpan.FromSeconds(5));
            LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            return true;
        });
        await using var services = CreateServices(Timeout.InfiniteTimeSpan);
        var options = CreateOptionsMonitor(services);
        using var factory = CreateFactory(services, options);
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var client = GetSharedClient(factory, CreateConfiguration(server.Uri));

        // act
        var inFlight = ExecuteAsync(client, fixture);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        if (disposeFactory)
        {
            factory.Dispose();
        }
        else
        {
            options.Change();
        }

        allowAnswer.Set();
        var first = await inFlight;
        var second = await ExecuteAsync(client, fixture);

        // assert
        new[] { first, second }.MatchInlineSnapshots(["""{"field":"a"}""", """{"field":"a"}"""]);
        Assert.Equal(1, server.AcceptedConnections);
        AssertDirectTransport(server);
    }

    [Fact]
    public async Task TryGetSharedClient_Should_ReuseConnection_When_NewClientHasSameHandler()
    {
        // arrange
        await using var server = CreateServer();
        await using var services = CreateServices(Timeout.InfiniteTimeSpan);
        var options = CreateOptionsMonitor(services);
        using var factory = CreateFactory(services, options);
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var configuration = CreateConfiguration(server.Uri);
        var first = GetSharedClient(factory, configuration);
        await ExecuteAsync(first, fixture);

        // act
        options.Change();
        var second = GetSharedClient(factory, configuration);
        await ExecuteAsync(second, fixture);

        // assert
        Assert.NotSame(first, second);
        Assert.Equal(1, server.AcceptedConnections);
        AssertDirectTransport(server);
    }

    [Fact]
    public async Task TryGetSharedClient_Should_UseNewConnection_When_HandlerWasReplaced()
    {
        // arrange
        await using var server = CreateServer();
        await using var services = CreateServices(TimeSpan.FromSeconds(1));
        var options = CreateOptionsMonitor(services);
        using var factory = CreateFactory(services, options);
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var configuration = CreateConfiguration(server.Uri);
        await ExecuteAsync(GetSharedClient(factory, configuration), fixture);

        // act
        await WaitForHandlerReplacementAsync(
            services.GetRequiredService<IHttpMessageHandlerFactory>());
        options.Change();
        await ExecuteAsync(GetSharedClient(factory, configuration), fixture);

        // assert
        Assert.Equal(2, server.AcceptedConnections);
        AssertDirectTransport(server);
    }

    [Fact]
    public async Task TryGetSharedClient_Should_PauseDirectTransportForOneHour_When_AnswerIsNotPlain()
    {
        // arrange
        await using var server = CreateServer("X : a");
        await using var services = CreateServices(Timeout.InfiniteTimeSpan);
        using var factory = CreateFactory(services, CreateOptionsMonitor(services));
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var configuration = CreateConfiguration(server.Uri);
        var start = Stopwatch.GetTimestamp();

        // act
        // The first client is replaced after three minutes, which starts the pause.
        foreach (var minutes in new[] { 0, 3, 6, 62, 64 })
        {
            var now = start + (minutes * 60 * Stopwatch.Frequency);
            await ExecuteAsync(GetSharedClient(factory, configuration, now), fixture);
        }

        // assert
        Assert.Equal(
            ["direct", "HttpClient", "HttpClient", "HttpClient", "HttpClient", "direct"],
            server.GetSenders());
    }

    [Fact]
    public async Task TryGetSharedClient_Should_UseDirectTransport_When_OptionsChangeAfterNonPlainAnswer()
    {
        // arrange
        await using var server = CreateServer("X : a");
        await using var services = CreateServices(Timeout.InfiniteTimeSpan);
        var options = CreateOptionsMonitor(services);
        using var factory = CreateFactory(services, options);
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var configuration = CreateConfiguration(server.Uri);
        await ExecuteAsync(GetSharedClient(factory, configuration), fixture);

        // act
        options.Change();
        await ExecuteAsync(GetSharedClient(factory, configuration), fixture);

        // assert
        Assert.Equal(["direct", "HttpClient", "direct"], server.GetSenders());
    }

    /// <summary>
    /// Creates a server whose first answer has the header line.
    /// </summary>
    private static LoopbackHttpServer CreateServer(string firstHeaderLine = "X: a")
    {
        var requestCount = 0;
        return new LoopbackHttpServer((stream, _) =>
        {
            var headerLine = Interlocked.Increment(ref requestCount) == 1
                ? firstHeaderLine
                : "X: a";
            stream.Write(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\n{headerLine}\r\n"
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: {Answer.Length}\r\n\r\n{Answer}"));
            return true;
        });
    }

    // Only a client without additional handlers uses the direct transport.
    private static ServiceProvider CreateServices(TimeSpan handlerLifetime)
    {
        var services = new ServiceCollection();
        services
            .AddHttpClient(HttpSourceSchemaClientConfiguration.DefaultClientName)
            .SetHandlerLifetime(handlerLifetime)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler())
            .RemoveAllLoggers();
        return services.BuildServiceProvider();
    }

    private static TestOptionsMonitor CreateOptionsMonitor(IServiceProvider services)
        => new(services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>());

    private static HttpSourceSchemaClientFactory CreateFactory(
        IServiceProvider services,
        TestOptionsMonitor options)
        => new(services.GetRequiredService<IHttpClientFactory>(), options);

    private static HttpSourceSchemaClient GetSharedClient(
        HttpSourceSchemaClientFactory factory,
        HttpSourceSchemaClientConfiguration configuration)
        => GetSharedClient(factory, configuration, Stopwatch.GetTimestamp());

    private static HttpSourceSchemaClient GetSharedClient(
        HttpSourceSchemaClientFactory factory,
        HttpSourceSchemaClientConfiguration configuration,
        long now)
    {
        var features = new FeatureCollection();
        features.Set(new FusionRequestOptions());
        var schema = FusionSchemaDefinition.Create(
            Utf8GraphQLParser.Parse(FileResource.Open("fusion1.graphql")),
            features: features);

        Assert.True(factory.TryGetSharedClient(schema, configuration, now, out var client));
        return (HttpSourceSchemaClient)client.Client;
    }

    private static async Task<string> ExecuteAsync(
        HttpSourceSchemaClient client,
        SourceSchemaClientTestFixture fixture)
    {
        var sourceText = "query { field }"u8.ToArray();
        var request = new SourceSchemaClientRequest
        {
            Node = fixture.RootNode,
            SchemaName = "a",
            OperationType = OperationType.Query,
            OperationSourceText = new OperationSourceText(
                "Op",
                OperationType.Query,
                sourceText,
                OperationSourceTextHash.Compute(sourceText)),
            OperationDocument = Utf8GraphQLOperationParser.Parse(sourceText)
        };
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var sink = new DataSink();

        await client.ExecuteBufferedAsync(
            context,
            request,
            sink,
            TestContext.Current.CancellationToken);
        return sink.Data;
    }

    private static async Task WaitForHandlerReplacementAsync(IHttpMessageHandlerFactory factory)
    {
        const string name = HttpSourceSchemaClientConfiguration.DefaultClientName;
        var current = factory.CreateHandler(name);
        var start = Stopwatch.GetTimestamp();

        while (ReferenceEquals(current, factory.CreateHandler(name)))
        {
            Assert.True(
                Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15),
                "The HTTP client handler was not replaced.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static void AssertDirectTransport(LoopbackHttpServer server)
        => Assert.All(server.GetSenders(), static sender => Assert.Equal("direct", sender));

    private static HttpSourceSchemaClientConfiguration CreateConfiguration(Uri baseAddress)
        => new("a", baseAddress);

    private static HttpSourceSchemaClientConfiguration CreateConfiguration(SourceSchemaClientCapabilities capabilities)
        => new("a", new Uri("http://localhost:5000/graphql"), capabilities: capabilities);

    private sealed class HttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class DataSink : ISourceSchemaResultSink
    {
        public string Data { get; private set; } = string.Empty;

        public bool OnResult(int requestIndex, SourceSchemaResult result)
        {
            using (result)
            {
                Data = result.Data.GetRawText();
            }

            return true;
        }
    }

    private sealed class TestOptionsMonitor(IOptionsMonitor<HttpClientFactoryOptions> options)
        : IOptionsMonitor<HttpClientFactoryOptions>
    {
        private Action<HttpClientFactoryOptions, string?>? _listener;

        public HttpClientFactoryOptions CurrentValue => options.CurrentValue;

        public HttpClientFactoryOptions Get(string? name) => options.Get(name);

        public IDisposable? OnChange(Action<HttpClientFactoryOptions, string?> listener)
        {
            _listener = listener;
            return null;
        }

        public void Change() => _listener?.Invoke(options.CurrentValue, null);
    }
}
