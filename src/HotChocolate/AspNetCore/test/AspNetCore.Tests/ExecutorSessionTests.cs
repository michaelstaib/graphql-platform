using System.Security.Claims;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Features;
using HotChocolate.Language;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HotChocolate.AspNetCore;

public class ExecutorSessionTests
{
    [Fact]
    public async Task ExecuteSingleAsync_Should_PopulateDefaultFeaturesAndContextData_When_UsingDefaultInterceptor()
    {
        // arrange
        var inner = await CreateExecutorAsync();
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"))
        };
        var document = Utf8GraphQLParser.Parse("{ ping }");
        var request = new GraphQLRequest(document);

        // act
        await session.ExecuteSingleAsync(
            httpContext,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var captured = Assert.IsType<OperationRequest>(capturing.LastRequest);
        Assert.True(captured.Features.IsReadOnly);
        Assert.Same(httpContext, captured.Features.Get<HttpContext>());
        Assert.Same(httpContext.User, captured.Features.Get<ClaimsPrincipal>());
        Assert.Equal(httpContext.User, captured.Features.Get<UserState>()?.User);
    }

    [Fact]
    public async Task ExecuteSingleAsync_Should_ExposeReadOnlyContextData_When_UsingDefaultInterceptor()
    {
        // arrange
        var inner = await CreateExecutorAsync();
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity("test"))
        };
        var document = Utf8GraphQLParser.Parse("{ ping }");
        var request = new GraphQLRequest(document);

        // act
        await session.ExecuteSingleAsync(
            httpContext,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var contextData = Assert.IsType<OperationRequest>(capturing.LastRequest).ContextData!;
        Assert.Equal(2, contextData.Count);
        Assert.Same(httpContext, contextData[nameof(HttpContext)]);
        Assert.Same(httpContext.User, contextData[nameof(ClaimsPrincipal)]);
        Assert.Throws<KeyNotFoundException>(() => contextData["Missing"]);
    }

    [Fact]
    public async Task ExecuteSingleAsync_Should_OmitClaimsPrincipalFeature_When_HttpContextUserIsNull()
    {
        // arrange
        var inner = await CreateExecutorAsync();
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpRequest = new Mock<HttpRequest>();
        httpRequest.SetupGet(r => r.Headers).Returns(new HeaderDictionary());
        var httpContext = new Mock<HttpContext>();
        httpContext.SetupGet(c => c.Features).Returns(new Microsoft.AspNetCore.Http.Features.FeatureCollection());
        httpContext.SetupGet(c => c.Request).Returns(httpRequest.Object);
        httpContext.SetupGet(c => c.User).Returns((ClaimsPrincipal)null!);
        var document = Utf8GraphQLParser.Parse("{ ping }");
        var request = new GraphQLRequest(document);

        // act
        await session.ExecuteSingleAsync(
            httpContext.Object,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var captured = Assert.IsType<OperationRequest>(capturing.LastRequest);
        Assert.Equal(2, captured.Features.Revision);
        Assert.False(captured.Features.TryGet<ClaimsPrincipal>(out _));
        Assert.Null(captured.ContextData![nameof(ClaimsPrincipal)]);
        Assert.Equal(2, captured.Features.Count());
    }

    [Fact]
    public async Task ExecuteSingleAsync_Should_InvokeCustomInterceptor_When_CustomInterceptorIsRegistered()
    {
        // arrange
        var inner = await CreateExecutorAsync(
            builder => builder.AddHttpRequestInterceptor<CustomMarkerInterceptor>());
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpContext = new DefaultHttpContext();
        var document = Utf8GraphQLParser.Parse("{ ping }");
        var request = new GraphQLRequest(document);

        // act
        await session.ExecuteSingleAsync(
            httpContext,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var captured = Assert.IsType<OperationRequest>(capturing.LastRequest);
        Assert.Equal("applied", captured.ContextData!["custom"]);
    }

    [Fact]
    public async Task ExecuteSingleAsync_Should_FallbackToSlowPath_When_VariablesJsonIsNullLiteral()
    {
        // arrange
        var inner = await CreateExecutorAsync();
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpContext = new DefaultHttpContext();
        var document = Utf8GraphQLParser.Parse("{ ping }");
        using var nullVariables = JsonDocument.Parse("null");
        var request = new GraphQLRequest(document, variables: nullVariables);

        // act
        await session.ExecuteSingleAsync(
            httpContext,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var captured = Assert.IsType<OperationRequest>(capturing.LastRequest);
        Assert.Null(captured.VariableValues);
    }

    [Fact]
    public async Task ExecuteSingleAsync_Should_FallbackToSlowPath_When_OperationPlanHeaderIsPresent()
    {
        // arrange
        var inner = await CreateExecutorAsync();
        var capturing = new CapturingRequestExecutor(inner);
        var session = new ExecutorSession(capturing);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[HttpHeaderKeys.OperationPlan] = HttpHeaderValues.IncludeOperationPlan;
        var document = Utf8GraphQLParser.Parse("{ ping }");
        var request = new GraphQLRequest(document);

        // act
        await session.ExecuteSingleAsync(
            httpContext,
            request,
            RequestFlags.AllowQuery,
            new GraphQLServerOptions());

        // assert
        var captured = Assert.IsType<OperationRequest>(capturing.LastRequest);
        Assert.Equal(true, captured.ContextData![ExecutionContextData.IncludeOperationPlan]);
    }

    private static async Task<IRequestExecutor> CreateExecutorAsync(
        Action<IRequestExecutorBuilder>? configure = null)
    {
        var builder = new ServiceCollection()
            .AddGraphQLServer()
            .AddQueryType<Query>();

        configure?.Invoke(builder);

        return await builder.BuildRequestExecutorAsync(
            cancellationToken: TestContext.Current.CancellationToken);
    }

    public sealed class Query
    {
        public string Ping() => "pong";
    }

    private sealed class CustomMarkerInterceptor : DefaultHttpRequestInterceptor
    {
        public override ValueTask OnCreateAsync(
            HttpContext context,
            IRequestExecutor requestExecutor,
            OperationRequestBuilder requestBuilder,
            CancellationToken cancellationToken)
        {
            requestBuilder.SetGlobalState("custom", "applied");
            return base.OnCreateAsync(context, requestExecutor, requestBuilder, cancellationToken);
        }
    }

    private sealed class CapturingRequestExecutor(IRequestExecutor inner) : IRequestExecutor
    {
        public IOperationRequest? LastRequest { get; private set; }

        public ISchemaDefinition Schema => inner.Schema;

        public ulong Version => inner.Version;

        public IFeatureCollection Features => inner.Features;

        public Task<IExecutionResult> ExecuteAsync(
            IOperationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return inner.ExecuteAsync(request, cancellationToken);
        }

        public Task<IResponseStream> ExecuteBatchAsync(
            OperationRequestBatch requestBatch,
            CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(requestBatch, cancellationToken);
    }
}
