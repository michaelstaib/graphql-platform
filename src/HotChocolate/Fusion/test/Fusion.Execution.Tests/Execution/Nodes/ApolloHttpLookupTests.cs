using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Transport.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion.Execution.Nodes;

public sealed class ApolloHttpLookupTests : FusionTestBase
{
    private const string Catalog =
        """
        extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

        type Query {
          products: [Product!]!
          brands: [Brand!]!
        }

        type Product @key(fields: "id") {
          id: ID!
        }

        type Brand {
          topProduct: Product!
        }

        type Subscription {
          productChanged: Product!
        }
        """;

    private const string Details =
        """
        extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

        type Product @key(fields: "id") {
          id: ID!
          name: String
        }
        """;

    private const string DependentLookupsQuery =
        """
        {
          brands { featured { name } }
          stores { featured { name } }
          regions { category { label } }
        }
        """;

    [Fact]
    public async Task ExecuteAsync_Should_MergeEntities_When_OperationAnswerHasNoErrors()
    {
        // arrange
        var lookupNodes = new List<ExecutionNode>();

        // act
        await using var result = await ExecuteAsync(
            "{ products { name } }",
            """{"data":{"products":[{"id":"1"},{"id":"2"}]}}""",
            """{"data":{"_entities":[{"name":"Table"},{"name":"Couch"}]}}""",
            lookupNodes);

        // assert
        Assert.IsType<ApolloOperationExecutionNode>(Assert.Single(lookupNodes));
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "products": [
                  {
                    "name": "Table"
                  },
                  {
                    "name": "Couch"
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_MergeEntityIntoEveryTarget_When_BatchAnswerHasNoErrors()
    {
        // arrange
        var lookupNodes = new List<ExecutionNode>();

        // act
        await using var result = await ExecuteAsync(
            "{ products { name } brands { topProduct { name } } }",
            """{"data":{"products":[{"id":"1"}],"brands":[{"topProduct":{"id":"1"}}]}}""",
            """{"data":{"_entities":[{"name":"Table"}]}}""",
            lookupNodes);

        // assert
        Assert.IsType<ApolloOperationBatchExecutionNode>(Assert.Single(lookupNodes));
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "products": [
                  {
                    "name": "Table"
                  }
                ],
                "brands": [
                  {
                    "topProduct": {
                      "name": "Table"
                    }
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReportError_When_OperationAnswerHasErrors()
    {
        // arrange
        var lookupNodes = new List<ExecutionNode>();

        // act
        await using var result = await ExecuteAsync(
            "{ products { name } }",
            """{"data":{"products":[{"id":"1"}]}}""",
            """
            {
              "data": { "_entities": [{ "name": null }] },
              "errors": [{ "message": "Name failed.", "path": ["_entities", 0, "name"] }]
            }
            """,
            lookupNodes);

        // assert
        Assert.IsType<ApolloOperationExecutionNode>(Assert.Single(lookupNodes));
        Assert.Equal(["products[0].name: Name failed."], FormatErrors(result));
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReportErrorForEveryTarget_When_BatchAnswerHasErrors()
    {
        // arrange
        var lookupNodes = new List<ExecutionNode>();

        // act
        await using var result = await ExecuteAsync(
            "{ products { name } brands { topProduct { name } } }",
            """{"data":{"products":[{"id":"1"}],"brands":[{"topProduct":{"id":"1"}}]}}""",
            """
            {
              "data": { "_entities": [{ "name": null }] },
              "errors": [{ "message": "Name failed.", "path": ["_entities", 0, "name"] }]
            }
            """,
            lookupNodes);

        // assert
        Assert.IsType<ApolloOperationBatchExecutionNode>(Assert.Single(lookupNodes));
        Assert.Equal(
            ["brands[0].topProduct.name: Name failed.", "products[0].name: Name failed."],
            FormatErrors(result));
    }

    [Theory]
    [InlineData("""{"data":{"_entities":[null]}}""", "")]
    [InlineData(
        """{"data":{"_entities":[]}}""",
        "products[0].name: The representation result at '$._entities' contains 0 entries, "
        + "but 1 were expected.")]
    [InlineData(
        "{}",
        "products[0].name: The representation result at '$._entities' must be an array "
        + "but was 'Undefined'.")]
    [InlineData(
        """{"data":{"_enti\uD800":0}}""",
        "products[0].name: Unexpected Execution Error")]
    public async Task ExecuteAsync_Should_ReturnResultOfObservedAnswer_When_AnswerLacksEntity(
        string lookupAnswer,
        string expectedErrors)
    {
        // arrange
        // A result callback makes the client wrap every answer in a source schema result.
        const string document = "{ products { name } }";
        const string rootAnswer = """{"data":{"products":[{"id":"1"}]}}""";
        var observedAnswers = 0;

        // act
        await using var result = await ExecuteAsync(document, rootAnswer, lookupAnswer, []);
        await using var observedResult = await ExecuteAsync(
            document,
            rootAnswer,
            lookupAnswer,
            [],
            onLookupResult: (_, _, _) => observedAnswers++);

        // assert
        Assert.Equal(1, observedAnswers);
        Assert.Equal(expectedErrors, string.Join('\n', FormatErrors(result)));
        Assert.Equal(observedResult.ToJson(), result.ToJson());
    }

    [Fact]
    public async Task ExecuteAsync_Should_FetchOnlyMissingEntity_When_ResultHoldsOtherEntity()
    {
        // arrange
        const string products =
            """
            extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

            type Query {
              products: [Product!]!
            }

            type Product @key(fields: "id") {
              id: ID!
              name: String
            }
            """;
        const string relations =
            """
            extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

            type Product @key(fields: "id") {
              id: ID!
              related: [Product!]!
            }
            """;
        var representations = new List<string>();
        var executor = await CreateExecutorAsync(
            [products, relations],
            body =>
            {
                using var request = JsonDocument.Parse(body);

                if (!request.RootElement.TryGetProperty("variables", out var variables)
                    || !variables.TryGetProperty("representations", out var value))
                {
                    return Json("""{"data":{"products":[{"id":"1","name":"Table"}]}}""");
                }

                representations.Add(value.GetRawText());
                return Json("""{"data":{"_entities":[{"name":"Couch"}]}}""");
            },
            _ => Json("""{"data":{"_entities":[{"related":[{"id":"1"},{"id":"2"}]}]}}"""),
            []);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ products { id name related { name } } }",
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal("""[{"__typename":"Product","id":"2"}]""", Assert.Single(representations));
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "products": [
                  {
                    "id": "1",
                    "name": "Table",
                    "related": [
                      {
                        "name": "Table"
                      },
                      {
                        "name": "Couch"
                      }
                    ]
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_MergeEntityIntoIncrementalResult_When_LookupIsDeferred()
    {
        // arrange
        var lookupNodes = new List<ExecutionNode>();

        // act
        await using var result = await ExecuteAsync(
            "{ products { id ... @defer { name } } }",
            """{"data":{"products":[{"id":"1"}]}}""",
            """{"data":{"_entities":[{"name":"Table"}]}}""",
            lookupNodes);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "products": [
                  {
                    "id": "1"
                  }
                ]
              },
              "pending": [
                {
                  "id": "0",
                  "path": [
                    "products"
                  ]
                }
              ],
              "incremental": [
                {
                  "id": "0",
                  "subPath": [
                    0
                  ],
                  "data": {
                    "name": "Table"
                  }
                }
              ],
              "completed": [
                {
                  "id": "0"
                }
              ],
              "hasNext": false
            }

            """);
        Assert.IsType<ApolloOperationExecutionNode>(Assert.Single(lookupNodes));
    }

    [Fact]
    public async Task ExecuteAsync_Should_MergeOwnEntityIntoEachEvent_When_EventsHoldSameKey()
    {
        // arrange
        const string subscriptionAnswer =
            """
            event: next
            data: {"data":{"productChanged":{"id":"1"}}}

            event: next
            data: {"data":{"productChanged":{"id":"1"}}}

            event: complete


            """;
        var lookupNodes = new List<ExecutionNode>();
        var lookupCount = 0;
        var executor = await CreateExecutorAsync(
            [Catalog, Details],
            _ => new StringContent(
                subscriptionAnswer.ReplaceLineEndings("\n"),
                Encoding.UTF8,
                "text/event-stream"),
            _ => Json($$$"""{"data":{"_entities":[{"name":"Name {{{++lookupCount}}}"}]}}"""),
            lookupNodes);
        var events = new List<string>();

        // act
        await using var result = await executor.ExecuteAsync(
            "subscription { productChanged { id name } }",
            TestContext.Current.CancellationToken);

        await foreach (var eventResult in result
            .ExpectResponseStream()
            .ReadResultsAsync()
            .WithCancellation(TestContext.Current.CancellationToken))
        {
            events.Add(eventResult.ToJson());
            await eventResult.DisposeAsync();
        }

        // assert
        Assert.All(lookupNodes, node => Assert.IsType<ApolloOperationExecutionNode>(node));
        events.MatchInlineSnapshots(
            [
                """
                {
                  "data": {
                    "productChanged": {
                      "id": "1",
                      "name": "Name 1"
                    }
                  }
                }
                """,
                """
                {
                  "data": {
                    "productChanged": {
                      "id": "1",
                      "name": "Name 2"
                    }
                  }
                }
                """
            ]);
    }

    // The root field is resolved by an OperationExecutionNode, the entities by an
    // ApolloOperationExecutionNode.
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task ExecuteAsync_Should_AskSourceAgain_When_DirectTransportIsRedirected(
        string redirectedSource)
    {
        // arrange
        Assert.SkipWhen(
            Debugger.IsAttached,
            "Requests have no deadline while debugging, and the direct transport needs one.");
        const string document = "{ products { name } }";
        await using var serverA = CreateServer(
            """{"data":{"products":[{"id":"1"}]}}""",
            isFirstRedirected: redirectedSource == "a");
        await using var serverB = CreateServer(
            """{"data":{"_entities":[{"name":"Table"}]}}""",
            isFirstRedirected: redirectedSource == "b");
        var executor = await CreateDirectExecutorAsync(serverA.Uri, serverB.Uri);

        // act
        await using var redirected = await executor.ExecuteAsync(
            document,
            TestContext.Current.CancellationToken);
        await using var direct = await executor.ExecuteAsync(
            document,
            TestContext.Current.CancellationToken);

        // assert
        var server = redirectedSource == "a" ? serverA : serverB;
        Assert.Equal([true, false, true], server.CapturedRequests.Select(IsDirectRequest));
        Assert.Single(
            server.CapturedRequests.Select(request => request.Split("\r\n\r\n")[1]).Distinct());
        Assert.Equal(direct.ToJson(), redirected.ToJson());
        redirected.MatchInlineSnapshot(
            """
            {
              "data": {
                "products": [
                  {
                    "name": "Table"
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_NotFetchProduct_When_AllDependenciesAreSkipped()
    {
        // arrange
        var lookups = new List<string>();
        var executor = await CreateDependentLookupsExecutorAsync(
            """{"data":{"brands":[],"stores":[],"regions":[{"id":"1"}]}}""",
            lookups);

        // act
        await using var result = await executor.ExecuteAsync(
            DependentLookupsQuery,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(["Category"], lookups);
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "brands": [],
                "stores": [],
                "regions": [
                  {
                    "category": {
                      "label": "Chairs"
                    }
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ExecuteAsync_Should_FetchProduct_When_OneOfItsDependenciesIsSkipped()
    {
        // arrange
        var lookups = new List<string>();
        var executor = await CreateDependentLookupsExecutorAsync(
            """{"data":{"brands":[],"stores":[{"id":"1"}],"regions":[{"id":"1"}]}}""",
            lookups);

        // act
        await using var result = await executor.ExecuteAsync(
            DependentLookupsQuery,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(["Category", "Product"], lookups.Order(StringComparer.Ordinal));
        result.MatchInlineSnapshot(
            """
            {
              "data": {
                "brands": [],
                "stores": [
                  {
                    "featured": {
                      "name": "Table"
                    }
                  }
                ],
                "regions": [
                  {
                    "category": {
                      "label": "Chairs"
                    }
                  }
                ]
              }
            }
            """);
    }

    [Theory]
    [InlineData(false, "Category, Product")]
    [InlineData(true, "Product")]
    public async Task ExecuteAsync_Should_NotFetchAvailableEntity_When_DependencyIsMarkedSkipped(
        bool skipRegionLookup,
        string expectedLookups)
    {
        // arrange
        // The region lookup delivers the category in both cases.
        const string rootAnswer =
            """{"data":{"brands":[],"stores":[{"id":"1"}],"regions":[{"id":"1"}]}}""";
        var lookups = new List<string>();
        var executor = await CreateDependentLookupsExecutorAsync(
            rootAnswer,
            lookups,
            (context, node, _) =>
            {
                if (skipRegionLookup)
                {
                    TrackSkippedLookup(context, node, "Region");
                }
            });

        // act
        await using var result = await executor.ExecuteAsync(
            DependentLookupsQuery,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(expectedLookups, string.Join(", ", lookups.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReportOnlyMissingResult_When_ContextGroupsExceedRentedLength()
    {
        // arrange
        // The lookup is one operation, for which the pool rents 16 entries. Every user has a
        // currency of its own, so the lookup sends 17 requests.
        const int userCount = 17;
        const string users =
            """
            extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

            type Query {
              users: [User!]!
            }

            type User @key(fields: "id") {
              id: ID!
              currencyCode: String!
              transactions: [Transaction!]!
              pending: [Transaction!]!
            }

            type Transaction @key(fields: "id") {
              id: ID!
            }
            """;
        const string amounts =
            """
            extend schema
              @link(
                url: "https://specs.apollo.dev/federation/v2.8"
                import: ["@key", "@external", "@context", "@fromContext"]
              )

            type User @key(fields: "id") @context(name: "userContext") {
              id: ID!
              currencyCode: String! @external
            }

            type Transaction @key(fields: "id") {
              id: ID!
              amount(currencyCode: String @fromContext(field: "$userContext { currencyCode }")): Int
            }
            """;
        var userAnswers = Enumerable.Range(1, userCount).Select(
            i => $$$"""
                {
                  "id": "{{{i}}}",
                  "currencyCode": "{{{i}}}",
                  "transactions": [{ "id": "{{{i}}}" }],
                  "pending": []
                }
                """);
        var rootAnswer = $$$"""{"data":{"users":[{{{string.Join(',', userAnswers)}}}]}}""";
        var requestCount = 0;
        var executor = await CreateExecutorAsync(
            [users, amounts],
            _ => Json(rootAnswer),
            body => AnswerLookups(
                body,
                variables =>
                {
                    requestCount++;
                    var currency = GetContextValue(variables);
                    return currency is "17" ? null : $$"""{"amount":{{currency}}}""";
                }),
            []);

        // act
        await using var result = await executor.ExecuteAsync(
            "{ users { transactions { amount } pending { amount } } }",
            TestContext.Current.CancellationToken);

        // assert
        using var document = JsonDocument.Parse(result.ToJson());
        var receivedAmounts = document.RootElement
            .GetProperty("data")
            .GetProperty("users")
            .EnumerateArray()
            .Select(user => user.GetProperty("transactions")[0].GetProperty("amount").GetRawText());
        Assert.Equal(userCount, requestCount);
        Assert.Equal(
            [.. Enumerable.Range(1, userCount - 1).Select(i => i.ToString()), "null"],
            receivedAmounts);
        Assert.Equal(
            ["users[16].transactions[0].amount: Unexpected Execution Error"],
            FormatErrors(result));
    }

    private static LoopbackHttpServer CreateServer(string answer, bool isFirstRedirected)
    {
        var requestCount = 0;
        return new LoopbackHttpServer((stream, _) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1 && isFirstRedirected)
            {
                stream.Write(
                    Encoding.ASCII.GetBytes(
                        "HTTP/1.1 307 Temporary Redirect\r\n"
                        + "Location: /moved\r\n"
                        + "Content-Length: 0\r\n"
                        + "\r\n"));
                return true;
            }

            return LoopbackHttpServer.WriteJsonResponse(stream, answer);
        });
    }

    // HttpClient writes the Accept header before the Content-Type header.
    private static bool IsDirectRequest(string request)
    {
        var lines = request.Split("\r\n");
        return lines[0] == "POST /graphql HTTP/1.1"
            && lines[2].StartsWith("Content-Type: ", StringComparison.Ordinal);
    }

    private static async Task<IRequestExecutor> CreateDirectExecutorAsync(Uri uriA, Uri uriB)
    {
        // Only a client without additional handlers uses the direct transport.
        var services = new ServiceCollection();
        services
            .AddHttpClient("a")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler())
            .RemoveAllLoggers();
        services
            .AddHttpClient("b")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler())
            .RemoveAllLoggers();
        services
            .AddGraphQLGateway()
            .AddInMemoryConfiguration(ComposeSchemaDocument(defaultListSize: 1, Catalog, Details))
            .AddHttpClientConfiguration("a", uriA)
            .AddHttpClientConfiguration("b", uriB);

        return await services.BuildGatewayAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<IExecutionResult> ExecuteAsync(
        string document,
        string rootAnswer,
        string lookupAnswer,
        List<ExecutionNode> lookupNodes,
        Action<OperationPlanContext, ExecutionNode, SourceSchemaResult>? onLookupResult = null)
    {
        var executor = await CreateExecutorAsync(
            [Catalog, Details],
            _ => Json(rootAnswer),
            _ => Json(lookupAnswer),
            lookupNodes,
            onLookupResult);

        return await executor.ExecuteAsync(document, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Creates a gateway for <see cref="DependentLookupsQuery"/> and adds the entity type of every
    /// product and category lookup to <paramref name="lookups"/>. The product lookup depends on the
    /// brand and the store lookup, the category lookup depends on the region lookup.
    /// </summary>
    private static Task<IRequestExecutor> CreateDependentLookupsExecutorAsync(
        string rootAnswer,
        List<string> lookups,
        Action<OperationPlanContext, ExecutionNode, SourceSchemaResult>? onResultB = null)
    {
        const string catalog =
            """
            extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

            type Query {
              brands: [Brand!]!
              stores: [Store!]!
              regions: [Region!]!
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
        const string relations =
            """
            extend schema @link(url: "https://specs.apollo.dev/federation/v2.3", import: ["@key"])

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

        return CreateExecutorAsync(
            [catalog, relations],
            body => body.Contains("representations", StringComparison.Ordinal)
                ? AnswerLookups(
                    body,
                    variables =>
                    {
                        var typeName = GetEntityTypeName(variables);
                        lookups.Add(typeName);
                        return typeName is "Product"
                            ? """{"name":"Table"}"""
                            : """{"label":"Chairs"}""";
                    })
                : Json(rootAnswer),
            body => AnswerLookups(
                body,
                variables => GetEntityTypeName(variables) is "Region"
                    ? """{"category":{"id":"1"}}"""
                    : """{"featured":{"id":"1"}}"""),
            [],
            onResultB);
    }

    private static void TrackSkippedLookup(
        OperationPlanContext context,
        ExecutionNode node,
        string entityTypeName)
    {
        var batchNode = Assert.IsType<ApolloOperationBatchExecutionNode>(node);

        for (var i = 0; i < batchNode.Lookups.Length; i++)
        {
            if (batchNode.Lookups[i].EntityTypeName == entityTypeName)
            {
                context.TrackSkippedDefinition(batchNode, batchNode.Operations[i]);
            }
        }
    }

    private static async Task<IRequestExecutor> CreateExecutorAsync(
        string[] schemas,
        Func<string, HttpContent> answerA,
        Func<string, HttpContent> answerB,
        List<ExecutionNode> nodesB,
        Action<OperationPlanContext, ExecutionNode, SourceSchemaResult>? onResultB = null)
    {
        var services = new ServiceCollection();
        services
            .AddHttpClient("a")
            .ConfigurePrimaryHttpMessageHandler(() => new AnswerHandler(answerA));
        services
            .AddHttpClient("b")
            .ConfigurePrimaryHttpMessageHandler(() => new AnswerHandler(answerB));
        services
            .AddGraphQLGateway()
            .AddInMemoryConfiguration(ComposeSchemaDocument(defaultListSize: 1, schemas))
            .AddHttpClientConfiguration("a", new Uri("http://localhost:5000/a"))
            .AddHttpClientConfiguration(
                "b",
                new Uri("http://localhost:5000/b"),
                onBeforeSend: (_, node, _) => nodesB.Add(node),
                onSourceSchemaResult: onResultB);

        return await services.BuildGatewayAsync(TestContext.Current.CancellationToken);
    }

    private static StringContent Json(string answer)
        => new(answer, Encoding.UTF8, "application/json");

    /// <summary>
    /// Answers every lookup of a request with one entity per representation. A lookup for which
    /// <paramref name="getEntity"/> returns <c>null</c> gets no result.
    /// </summary>
    private static StringContent AnswerLookups(string body, Func<JsonElement, string?> getEntity)
    {
        using var document = JsonDocument.Parse(body);

        if (document.RootElement.ValueKind is not JsonValueKind.Array)
        {
            return Json($$"""{"data":{{FormatEntities(document.RootElement, getEntity)}}}""");
        }

        var results = new StringBuilder();
        var requestIndex = 0;

        foreach (var request in document.RootElement.EnumerateArray())
        {
            if (FormatEntities(request, getEntity) is { } data)
            {
                results
                    .Append($$"""{"requestIndex":{{requestIndex}},"data":{{data}}}""")
                    .Append('\n');
            }

            requestIndex++;
        }

        return new StringContent(results.ToString(), Encoding.UTF8, "application/jsonl");
    }

    private static string? FormatEntities(JsonElement request, Func<JsonElement, string?> getEntity)
    {
        var variables = request.GetProperty("variables");

        if (getEntity(variables) is not { } entity)
        {
            return null;
        }

        var count = variables.GetProperty("representations").GetArrayLength();
        return $$"""{"_entities":[{{string.Join(',', Enumerable.Repeat(entity, count))}}]}""";
    }

    private static string GetEntityTypeName(JsonElement variables)
        => variables.GetProperty("representations")[0].GetProperty("__typename").GetString()!;

    private static string GetContextValue(JsonElement variables)
        => variables.EnumerateObject().Single(t => t.Name != "representations").Value.GetString()!;

    private static IEnumerable<string> FormatErrors(IExecutionResult result)
        => result.ExpectOperationResult().Errors
            .Select(error => $"{error.Path!.Print()}: {error.Message}")
            .Order(StringComparer.Ordinal);

    private sealed class AnswerHandler(Func<string, HttpContent> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(body) };
        }
    }
}
