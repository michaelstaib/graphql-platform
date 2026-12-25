using System.Net.WebSockets;
using System.Text;
using HotChocolate.AspNetCore.Tests.Utilities;
using HotChocolate.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.AspNetCore.Subscriptions;

public sealed class WebSocketConnectionTests(TestServerFactory serverFactory)
    : ServerTestBase(serverFactory)
{
    private static readonly Uri s_subscriptionUri = new("ws://localhost:5000/graphql");

    [Theory]
    [InlineData(new[] { "graphql-transport-ws", "graphql-ws" }, "graphql-transport-ws")]
    [InlineData(new[] { "graphql-ws", "graphql-transport-ws" }, "graphql-ws")]
    [InlineData(new[] { "foo", "graphql-ws" }, "graphql-ws")]
    [InlineData(new[] { "graphql-transport-ws" }, "graphql-transport-ws")]
    [InlineData(new[] { "graphql-ws" }, "graphql-ws")]
    public async Task TryAcceptConnection_Should_AcceptFirstSupportedProtocol_When_AnySupported(
        string[] protocols,
        string expectedProtocol)
    {
        // arrange
        using var testServer = CreateStarWarsServer();
        var client = CreateWebSocketClient(testServer, protocols);

        // act
        using var webSocket = await client.ConnectAsync(
            s_subscriptionUri,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(expectedProtocol, webSocket.SubProtocol);
    }

    [Fact]
    public async Task TryAcceptConnection_Should_CloseWithProtocolError_When_NoneSupported()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var testServer = CreateStarWarsServer();
        var client = CreateWebSocketClient(testServer, ["foo", "bar"]);

        // act
        using var webSocket = await client.ConnectAsync(s_subscriptionUri, ct);
        await webSocket.ReceiveAsync(new byte[1024], ct);

        // assert
        Assert.Equal(WebSocketCloseStatus.ProtocolError, webSocket.CloseStatus);
    }

    [Theory]
    [InlineData("graphql-transport-ws")]
    [InlineData("graphql-ws")]
    public async Task ReadMessageAsync_Should_CloseWithMessageTooBig_When_MessageExceedsMaxAllowedMessageSize(
        string protocol)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var testServer = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQL()
                .ModifyServerOptions(o => o.Sockets.MaxAllowedMessageSize = 1024));
        var client = CreateWebSocketClient(testServer, [protocol]);
        using var webSocket = await client.ConnectAsync(s_subscriptionUri, ct);

        // act
        var padding = new string('X', 64 * 1024);
        var message = Encoding.UTF8.GetBytes(
            $$$"""{"type":"connection_init","payload":{"data":"{{{padding}}}"}}""");
        await webSocket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, ct);
        await webSocket.ReceiveAsync(new byte[4096], ct);

        // assert
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, webSocket.CloseStatus);
    }

    [Fact]
    public async Task MapGraphQL_Should_AcceptConnection_When_FeatureReportsWebSocketRequestOnce()
    {
        // arrange
        using var testServer = ServerFactory.Create(
            services => services
                .AddRouting()
                .AddGraphQLServer()
                .AddQueryType(d => d.Name("Query").Field("foo").Resolve("bar")),
            app => app
                .Use(next => context =>
                {
                    var feature = context.Features.Get<IHttpWebSocketFeature>()!;
                    context.Features.Set<IHttpWebSocketFeature>(
                        new SingleAnswerWebSocketFeature(feature));
                    return next(context);
                })
                .UseRouting()
                .UseEndpoints(endpoints => endpoints.MapGraphQL()));
        var client = CreateWebSocketClient(testServer, ["graphql-transport-ws"]);

        // act
        using var webSocket = await client.ConnectAsync(
            s_subscriptionUri,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal("graphql-transport-ws", webSocket.SubProtocol);
    }

    private static WebSocketClient CreateWebSocketClient(
        TestServer testServer,
        string[] protocols)
    {
        var client = testServer.CreateWebSocketClient();

        foreach (var protocol in protocols)
        {
            client.SubProtocols.Add(protocol);
        }

        return client;
    }

    /// <summary>
    /// Reports a WebSocket request only for the first read.
    /// </summary>
    private sealed class SingleAnswerWebSocketFeature(IHttpWebSocketFeature inner)
        : IHttpWebSocketFeature
    {
        private int _readCount;

        public bool IsWebSocketRequest
            => Interlocked.Increment(ref _readCount) == 1 && inner.IsWebSocketRequest;

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
            => inner.AcceptAsync(context);
    }
}
