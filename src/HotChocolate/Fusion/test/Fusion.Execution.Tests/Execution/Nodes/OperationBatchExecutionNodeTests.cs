using System.Net;
using System.Text;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Clients;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion.Execution.Nodes;

public sealed class OperationBatchExecutionNodeTests : FusionTestBase
{
    private const string Catalog =
        """
        type Query {
          brands: [Brand!]!
          stores: [Store!]!
          regions: [Region!]!
          productById(id: ID!): Product @lookup
          categoryById(id: ID!): Category @lookup
        }

        type Brand @key(fields: "id") {
          id: ID!
        }

        type Store @key(fields: "id") {
          id: ID!
        }

        type Region @key(fields: "id") {
          id: ID!
        }

        type Product @key(fields: "id") {
          id: ID!
          name: String
        }

        type Category @key(fields: "id") {
          id: ID!
          label: String
        }
        """;

    private const string Relations =
        """
        type Query {
          brandById(id: ID!): Brand @lookup
          storeById(id: ID!): Store @lookup
          regionById(id: ID!): Region @lookup
        }

        type Brand @key(fields: "id") {
          id: ID!
          featured: Product!
        }

        type Store @key(fields: "id") {
          id: ID!
          featured: Product!
        }

        type Region @key(fields: "id") {
          id: ID!
          category: Category!
        }

        type Product @key(fields: "id") {
          id: ID!
        }

        type Category @key(fields: "id") {
          id: ID!
        }
        """;

    [Theory]
    [InlineData(false, "Category, Product")]
    [InlineData(true, "Product")]
    public async Task ExecuteAsync_Should_NotFetchAvailableEntity_When_DependencyIsMarkedSkipped(
        bool skipRegionLookup,
        string expectedLookups)
    {
        // arrange
        // The region lookup delivers the category in both cases. There are no brands, so the
        // product lookup has one dependency that is skipped and one that delivers data.
        var lookups = new List<string>();
        var services = new ServiceCollection();
        services
            .AddHttpClient("a")
            .ConfigurePrimaryHttpMessageHandler(
                () => new AnswerHandler(operation => AnswerCatalog(operation, lookups)));
        services
            .AddHttpClient("b")
            .ConfigurePrimaryHttpMessageHandler(() => new AnswerHandler(AnswerRelations));
        services
            .AddGraphQLGateway()
            .AddInMemoryConfiguration(
                ComposeSchemaDocument(defaultListSize: 1, Catalog, Relations))
            .AddHttpClientConfiguration("a", new Uri("http://localhost:5000/a"))
            .AddHttpClientConfiguration(
                "b",
                new Uri("http://localhost:5000/b"),
                onSourceSchemaResult: (context, node, _) =>
                {
                    if (skipRegionLookup)
                    {
                        TrackSkippedLookup(context, node, "Region");
                    }
                });
        var executor = await services.BuildGatewayAsync(TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            """
            {
              brands { featured { name } }
              stores { featured { name } }
              regions { category { label } }
            }
            """,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(expectedLookups, string.Join(", ", lookups.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task ExecuteAsync_Should_DisposeResult_When_AnswerOfMergedLookupIsNotAnObject()
    {
        // arrange
        // Both lookups deliver the same product, so the merged product lookup has one variable set.
        var lookupResults = new List<SourceSchemaResult>();
        var services = new ServiceCollection();
        services
            .AddHttpClient("a")
            .ConfigurePrimaryHttpMessageHandler(() => new RawAnswerHandler(
                body => body.Contains("productById", StringComparison.Ordinal)
                    ? "[]"
                    : """{"data":{"brands":[{"id":"1"}],"stores":[{"id":"1"}]}}"""));
        services
            .AddHttpClient("b")
            .ConfigurePrimaryHttpMessageHandler(() => new AnswerHandler(
                operation => operation.Contains("storeById", StringComparison.Ordinal)
                    ? """{"storeById":{"featured":{"id":"1"}}}"""
                    : """{"brandById":{"featured":{"id":"1"}}}"""));
        services
            .AddGraphQLGateway()
            .AddInMemoryConfiguration(
                ComposeSchemaDocument(defaultListSize: 1, Catalog, Relations))
            .AddHttpClientConfiguration(
                "a",
                new Uri("http://localhost:5000/a"),
                onSourceSchemaResult: (_, node, lookupResult) =>
                {
                    if (node is OperationBatchExecutionNode batchNode
                        && batchNode.Operations.Length == 1)
                    {
                        lookupResults.Add(lookupResult);
                    }
                })
            .AddHttpClientConfiguration("b", new Uri("http://localhost:5000/b"));
        var executor = await services.BuildGatewayAsync(TestContext.Current.CancellationToken);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ brands { featured { name } } stores { featured { name } } }",
            TestContext.Current.CancellationToken);

        // assert
        var disposed = Assert.Single(lookupResults);
        Assert.IsType<ObjectDisposedException>(Record.Exception(() => disposed.Data));
    }

    private static string AnswerCatalog(string operation, List<string> lookups)
    {
        if (operation.Contains("productById", StringComparison.Ordinal))
        {
            lookups.Add("Product");
            return """{"productById":{"name":"Table"}}""";
        }

        if (operation.Contains("categoryById", StringComparison.Ordinal))
        {
            lookups.Add("Category");
            return """{"categoryById":{"label":"Chairs"}}""";
        }

        return """{"brands":[],"stores":[{"id":"1"}],"regions":[{"id":"1"}]}""";
    }

    private static string AnswerRelations(string operation)
        => operation.Contains("storeById", StringComparison.Ordinal)
            ? """{"storeById":{"featured":{"id":"1"}}}"""
            : """{"regionById":{"category":{"id":"1"}}}""";

    private static void TrackSkippedLookup(
        OperationPlanContext context,
        ExecutionNode node,
        string entityTypeName)
    {
        var batchNode = Assert.IsType<OperationBatchExecutionNode>(node);

        foreach (var operation in batchNode.Operations)
        {
            if (operation.LookupTypeName == entityTypeName)
            {
                context.TrackSkippedDefinition(batchNode, operation);
            }
        }
    }

    /// <summary>
    /// Answers a request with the JSON that <paramref name="getAnswer"/> returns for its body.
    /// </summary>
    private sealed class RawAnswerHandler(Func<string, string> getAnswer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(getAnswer(body), Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>
    /// Answers every operation of a request with the data that <paramref name="getData"/> returns
    /// for its document.
    /// </summary>
    private sealed class AnswerHandler(Func<string, string> getData) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = CreateAnswer(document.RootElement)
            };
        }

        private StringContent CreateAnswer(JsonElement body)
        {
            if (body.ValueKind is not JsonValueKind.Array)
            {
                return new StringContent(
                    $$"""{"data":{{GetData(body)}}}""",
                    Encoding.UTF8,
                    "application/json");
            }

            var results = body.EnumerateArray().Select(
                (request, index) => $$"""{"requestIndex":{{index}},"data":{{GetData(request)}}}""");

            return new StringContent(
                string.Join('\n', results),
                Encoding.UTF8,
                "application/jsonl");
        }

        private string GetData(JsonElement request)
            => getData(request.GetProperty("query").GetString()!);
    }
}
