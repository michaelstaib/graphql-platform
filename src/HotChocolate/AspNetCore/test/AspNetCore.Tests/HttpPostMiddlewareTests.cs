#if !NET11_0_OR_GREATER
using System.Net.Http.Json;
#endif
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using HotChocolate.AspNetCore.Formatters;
using HotChocolate.AspNetCore.Instrumentation;
using HotChocolate.AspNetCore.Parsers;
using HotChocolate.AspNetCore.Tests.Utilities;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Transport.Formatters;
using HotChocolate.Transport.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using HttpRequestDelegate = Microsoft.AspNetCore.Http.RequestDelegate;

namespace HotChocolate.AspNetCore;

public sealed class HttpPostMiddlewareTests(TestServerFactory serverFactory)
    : ServerTestBase(serverFactory)
{
    private const string CreateReviewMutation =
        "mutation { createReview(episode: NEW_HOPE, review: { stars: 5 }) { stars } }";

    private static readonly Uri s_url = new("http://localhost:5000/graphql");

    [Fact]
    public async Task Simple_IsAlive_Test()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = "{ __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task LimitTokenCount_Success()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQL()
                .ModifyParserOptions(o => o.MaxAllowedNodes = 6));

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = "{ s: __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task LimitTokenCount_Fail()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyParserOptions(o => o.MaxAllowedNodes = 6));

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = "{ s: __typename t: __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [CulturedFact(["en-US"])]
    public async Task Post_Should_ReturnBadRequest_When_DocumentHasMoreNodesThanTheDefaultLimit()
    {
        // arrange
        var server = CreateStarWarsServer();
        server.PreserveExecutionContext = true;
        var episodes = string.Join(" ", Enumerable.Repeat("JEDI", count: 50_000));

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = $"{{ heroes(episodes: [{episodes}]) {{ name }} }}" });

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "ContentType": "application/graphql-response+json; charset=utf-8",
              "StatusCode": "BadRequest",
              "Data": null,
              "Errors": [
                {
                  "message": "Document contains more than 50,000 nodes. Parsing aborted.",
                  "locations": [
                    {
                      "line": 1,
                      "column": 249981
                    }
                  ],
                  "extensions": {
                    "code": "HC0011"
                  }
                }
              ],
              "Extensions": null
            }
            """);
    }

    [Fact]
    public async Task Post_Should_ReturnBadRequest_When_BatchHasMoreNodesThanAllowed()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching)
                .ModifyParserOptions(o => o.MaxAllowedNodesPerBatch = 11));

        // act
        var result = await server.PostAsync(
            """
            [{ "query": "{ a: __typename }" }, { "query": "{ b: __typename }" }]
            """);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "ContentType": "application/graphql-response+json; charset=utf-8",
              "StatusCode": "BadRequest",
              "Data": null,
              "Errors": [
                {
                  "message": "The documents of the batch contain more than 11 nodes together. Parsing aborted.",
                  "locations": [
                    {
                      "line": 1,
                      "column": 6
                    }
                  ],
                  "extensions": {
                    "code": "HC0011"
                  }
                }
              ],
              "Extensions": null
            }
            """);
    }

    [CulturedFact(["en-US"])]
    public async Task Post_Should_ReturnBadRequest_When_BatchHasMoreNodesThanTheDefaultLimit()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching));
        server.PreserveExecutionContext = true;
        var values = string.Join(" ", Enumerable.Repeat("1", count: 49_000));
        var request = $$"""{ "query": "{ a(b: [{{values}}]) }" }""";
        var batch = $"[{string.Join(",", Enumerable.Repeat(request, count: 11))}]";

        // act
        var result = await server.PostAsync(batch);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "ContentType": "application/graphql-response+json; charset=utf-8",
              "StatusCode": "BadRequest",
              "Data": null,
              "Errors": [
                {
                  "message": "The documents of the batch contain more than 500,000 nodes together. Parsing aborted.",
                  "locations": [
                    {
                      "line": 1,
                      "column": 19833
                    }
                  ],
                  "extensions": {
                    "code": "HC0011"
                  }
                }
              ],
              "Extensions": null
            }
            """);
    }

    [Fact]
    public async Task MapGraphQLHttp_Simple_IsAlive_Test()
    {
        // arrange
        var server = CreateServer(endpoint => endpoint.MapGraphQLHttp());

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = "{ __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Serialize_Payload_With_Whitespaces()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: sc => sc.AddGraphQLServer().AddHttpResponseFormatter(indented: true));

        // act
        var result = await server.PostRawAsync(
            new ClientQueryRequest { Query = "{ __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Serialize_Payload_Without_Extra_Whitespaces()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: sc => sc.AddGraphQLServer().AddHttpResponseFormatter(indented: false));

        // act
        var result = await server.PostRawAsync(
            new ClientQueryRequest { Query = "{ __typename }" });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Simple_IsAlive_Test_On_Non_GraphQL_Path()
    {
        // arrange
        var server = CreateStarWarsServer("/foo");

        // act
        var result = await server.PostAsync(
            new ClientQueryRequest { Query = "{ __typename }" },
            "/foo");

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_GetHeroName()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        {
                            hero {
                                name
                            }
                        }
                        """
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Post_Should_ExecuteSentQuery_When_PreviousRequestSentDocumentId()
    {
        // arrange
        var server = CreateStarWarsServer();

        await server.PostAsync(
            new ClientQueryRequest
            {
                Id = "acb8d5d513c260b3cef3e3a12b0e29af",
                Query = "{ __typename }"
            });

        // act
        var result = await server.PostAsync(new ClientQueryRequest { Query = "{ hero { name } }" });

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "ContentType": "application/graphql-response+json; charset=utf-8",
              "StatusCode": "OK",
              "Data": {
                "hero": {
                  "name": "R2-D2"
                }
              },
              "Errors": null,
              "Extensions": null
            }
            """);
    }

    [Fact]
    public async Task SingleRequest_GetHeroName_Casing_Is_Preserved()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        {
                            HERO: hero {
                                name
                            }
                        }
                        """
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_GetHeroName_With_EnumVariable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($episode: Episode!) {
                            hero(episode: $episode) {
                                name
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "episode", "NEW_HOPE" } }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Override_OnWriteResponseHeaders()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s.AddGraphQLServer().AddHttpResponseFormatter<CustomFormatter>());

        // act
        var result =
            await server.PostHttpAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($episode: Episode!) {
                            hero(episode: $episode) {
                                name
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "episode", "NEW_HOPE" } }
                });

        // assert
        result.MatchInlineSnapshot(
            """
            Headers:
            Vary: Accept
            abc: def
            Content-Type: application/graphql-response+json; charset=utf-8
            Content-Length: 34
            -------------------------->
            Status Code: OK
            -------------------------->
            {"data":{"hero":{"name":"R2-D2"}}}
            """);
    }

    private sealed class CustomFormatter : DefaultHttpResponseFormatter
    {
        protected override void OnWriteResponseHeaders(
            OperationResult result,
            FormatInfo format,
            IHeaderDictionary headers)
        {
            headers.TryAdd("abc", "def");
        }
    }

    [Fact]
    public async Task SingleRequest_GetHumanName_With_StringVariable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query h($id: String!) {
                            human(id: $id) {
                                name
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "id", "1000" } }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Single_Diagnostic_Listener_Is_Triggered()
    {
        // arrange
        var listenerA = new TestListener();

        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listenerA));

        // act
        await server.PostRawAsync(
            new ClientQueryRequest
            {
                Query =
                    """
                    {
                        ... @defer {
                            wait(m: 300)
                        }
                        hero(episode: NEW_HOPE) {
                            name
                            ... on Droid @defer(label: "my_id") {
                                id
                            }
                        }
                    }
                    """
            });

        // assert
        Assert.True(listenerA.Triggered);
    }

    [Fact]
    public async Task Aggregate_Diagnostic_All_Listeners_Are_Triggered()
    {
        // arrange
        var listenerA = new TestListener();
        var listenerB = new TestListener();

        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listenerA)
                .AddDiagnosticEventListener(_ => listenerB));

        // act
        await server.PostRawAsync(
            new ClientQueryRequest
            {
                Query =
                    """
                    {
                        ... @defer {
                            wait(m: 300)
                        }
                        hero(episode: NEW_HOPE) {
                            name
                            ... on Droid @defer(label: "my_id") {
                                id
                            }
                        }
                    }
                    """
            });

        // assert
        Assert.True(listenerA.Triggered);
        Assert.True(listenerB.Triggered);
    }

    [Fact]
    public async Task SingleRequest_CreateReviewForEpisode_With_ObjectVariable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        mutation CreateReviewForEpisode(
                            $ep: Episode!
                            $review: ReviewInput!) {
                            createReview(episode: $ep, review: $review) {
                                stars
                                commentary
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?>
                    {
                        { "ep", "EMPIRE" },
                        {
                            "review",
                            new Dictionary<string, object>
                            {
                                { "stars", 5 }, { "commentary", "This is a great movie!" }
                            }
                        }
                    }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_CreateReviewForEpisode_Omit_NonNull_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        mutation CreateReviewForEpisode(
                            $ep: Episode!
                            $review: ReviewInput!) {
                            createReview(episode: $ep, review: $review) {
                                stars
                                commentary
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?>
                    {
                        {
                            "review",
                            new Dictionary<string, object?>
                            {
                                { "stars", 5 }, { "commentary", "This is a great movie!" }
                            }
                        }
                    }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_CreateReviewForEpisode_Variables_In_ObjectValue()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        mutation CreateReviewForEpisode(
                            $ep: Episode!
                            $stars: Int!
                            $commentary: String!) {
                            createReview(episode: $ep, review: {
                                stars: $stars
                                commentary: $commentary
                            } ) {
                                stars
                                commentary
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?>
                    {
                        { "ep", "EMPIRE" },
                        { "stars", 5 },
                        { "commentary", "This is a great movie!" }
                    }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_CreateReviewForEpisode_Variables_Unused()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        mutation CreateReviewForEpisode(
                            $ep: Episode!
                            $stars: Int!
                            $commentary: String!
                            $foo: Float) {
                            createReview(episode: $ep, review: {
                                stars: $stars
                                commentary: $commentary
                            } ) {
                                stars
                                commentary
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?>
                    {
                        { "ep", "EMPIRE" },
                        { "stars", 5 },
                        { "commentary", "This is a great movie!" }
                    }
                });

        // assert
        result.MatchSnapshot();
    }

    [InlineData("a")]
    [InlineData("b")]
    [Theory]
    public async Task SingleRequest_Execute_Specific_Operation(
        string operationName)
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query a {
                            a: hero {
                                name
                            }
                        }

                        query b {
                            b: hero {
                                name
                            }
                        }
                        """,
                    OperationName = operationName
                });

        // assert
        result.MatchSnapshot(operationName);
    }

    [Fact]
    public async Task SingleRequest_ValidationError()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        {
                            hero(episode: $episode) {
                                name
                            }
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "episode", "NEW_HOPE" } }
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_SyntaxError()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        {
                            ähero {
                                name
                            }
                        }
                        """
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Double_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($d: Float) {
                             double_arg(d: $d)
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "d", 1.539 } }
                },
                "/arguments");

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Double_Max_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($d: Float) {
                             double_arg(d: $d)
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "d", double.MaxValue } }
                },
                "/arguments");

        // assert
        new { double.MaxValue, result }.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Double_Min_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($d: Float) {
                             double_arg(d: $d)
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "d", double.MinValue } }
                },
                "/arguments");

        // assert
        new { double.MinValue, result }.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Decimal_Max_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($d: Decimal) {
                             decimal_arg(d: $d)
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "d", decimal.MaxValue } }
                },
                "/arguments");

        // assert
        new { decimal.MaxValue, result }.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Decimal_Min_Variable()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        query ($d: Decimal) {
                             decimal_arg(d: $d)
                        }
                        """,
                    Variables = new Dictionary<string, object?> { { "d", decimal.MinValue } }
                },
                "/arguments");

        // assert
        new { decimal.MinValue, result }.MatchSnapshot();
    }

    [Fact]
    public async Task SingleRequest_Incomplete()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result = await server.PostAsync("{ \"query\":    ");

        // assert
        result.MatchSnapshot();
    }

    [InlineData("{}", 1)]
    [InlineData("{ }", 2)]
    [InlineData("{\n}", 3)]
    [InlineData("{\r\n}", 4)]
    [Theory]
    public async Task SingleRequest_Empty(string request, int id)
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result = await server.PostAsync(request);

        // assert
        result.MatchSnapshot(id);
    }

    [InlineData("[]", 1)]
    [InlineData("[ ]", 2)]
    [InlineData("[\n]", 3)]
    [InlineData("[\r\n]", 4)]
    [Theory]
    public async Task BatchRequest_Empty(string request, int id)
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result = await server.PostAsync(request);

        // assert
        result.MatchSnapshot(id);
    }

    [Fact]
    public async Task EmptyRequest()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var result = await server.PostAsync(string.Empty);

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Ensure_Middleware_Mapping()
    {
        // arrange
        var server = CreateStarWarsServer("/foo");

        // act
        var result = await server.PostAsync(string.Empty);

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Throw_Custom_GraphQL_Error()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s.AddGraphQLServer()
                .AddHttpRequestInterceptor<ErrorRequestInterceptor>());

        // act
        var result =
            await server.PostAsync(
                new ClientQueryRequest
                {
                    Query =
                        """
                        {
                            hero {
                                name
                            }
                        }
                        """
                });

        // assert
        result.MatchSnapshot();
    }

    [Fact]
    public async Task Strip_Null_Values_Variant_1()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s.AddGraphQLServer().AddHttpResponseFormatter(
                _ => new DefaultHttpResponseFormatter(
                    new HttpResponseFormatterOptions
                    {
                        Json = new JsonResultFormatterOptions
                        {
                            NullIgnoreCondition = JsonNullIgnoreCondition.Fields
                        }
                    })));
        var client = server.CreateClient();

        // act
        using var request = new HttpRequestMessage(HttpMethod.Post, s_url);
        request.Content = JsonContent.Create(new ClientQueryRequest { Query = "{ __schema { description } }" });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        // expected response content-type: application/json
        // expected status code: 200
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 24
                -------------------------->
                Status Code: OK
                -------------------------->
                {"data":{"__schema":{}}}
                """);
    }

    [Fact]
    public async Task Strip_Null_Values_Variant_2()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s.AddGraphQLServer().AddHttpResponseFormatter(
                new HttpResponseFormatterOptions
                {
                    Json = new JsonResultFormatterOptions { NullIgnoreCondition = JsonNullIgnoreCondition.Fields }
                }));
        var client = server.CreateClient();

        // act
        using var request = new HttpRequestMessage(HttpMethod.Post, s_url);
        request.Content = JsonContent.Create(new ClientQueryRequest { Query = "{ __schema { description } }" });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        // expected response content-type: application/json
        // expected status code: 200
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 24
                -------------------------->
                Status Code: OK
                -------------------------->
                {"data":{"__schema":{}}}
                """);
    }

    [Fact]
    public async Task Strip_Null_Elements()
    {
        // arrange
        var url = new Uri("http://localhost:5000/test");

        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer("test")
                .AddQueryType<NullListQuery>()
                .AddHttpResponseFormatter(
                    new HttpResponseFormatterOptions
                    {
                        Json = new JsonResultFormatterOptions { NullIgnoreCondition = JsonNullIgnoreCondition.Lists }
                    }));
        var client = server.CreateClient();

        // act
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = JsonContent.Create(new ClientQueryRequest { Query = "{ nullValues }" });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        // expected response content-type: application/json
        // expected status code: 200
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 31
                -------------------------->
                Status Code: OK
                -------------------------->
                {"data":{"nullValues":["abc"]}}
                """);
    }

    [Fact]
    public async Task VariableBatch_Should_ReportReasonToDiagnostics_When_BatchingIsDisabled()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.Batching = AllowedBatching.None));

        // act
        var result = await server.PostAsync(
            """
            {
              "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
              "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
            }
            """);

        // assert
        var diagnosticError = Assert.Single(listener.Errors);
        Assert.Equal(
            "Variable batching is disabled. Enable it with GraphQLServerOptions.Batching.",
            diagnosticError.Message);
        Assert.NotNull(result.Errors);
        var responseError = Assert.Single(result.Errors);
        Assert.Equal("Invalid GraphQL Request.", responseError["message"]);
    }

    [Fact]
    public async Task VariableBatch_Should_ReportBatchSizeToDiagnostics_When_MaxSizeIsExceeded()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.MaxBatchSize = 1));

        // act
        var result = await server.PostAsync(
            """
            {
              "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
              "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
            }
            """);

        // assert
        var diagnosticError = Assert.Single(listener.Errors);
        Assert.Equal(
            "The batch size exceeds the maximum allowed batch size of 1.",
            diagnosticError.Message);
        Assert.NotNull(result.Errors);
        var responseError = Assert.Single(result.Errors);
        Assert.Equal(
            "The batch size exceeds the maximum allowed batch size of 1.",
            responseError["message"]);
    }

    [Fact]
    public async Task RequestBatch_Should_ReportReasonToDiagnostics_When_BatchingIsDisabled()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.Batching = AllowedBatching.None));

        // act
        var result = await server.PostAsync(
            """
            [
              { "query": "{ hero(episode: NEW_HOPE) { name } }" },
              { "query": "{ hero(episode: EMPIRE) { name } }" }
            ]
            """);

        // assert
        var diagnosticError = Assert.Single(listener.Errors);
        Assert.Equal(
            "Request batching is disabled. Enable it with GraphQLServerOptions.Batching.",
            diagnosticError.Message);
        Assert.NotNull(result.Errors);
        var responseError = Assert.Single(result.Errors);
        Assert.Equal("Invalid GraphQL Request.", responseError["message"]);
    }

    [Fact]
    public async Task RequestBatch_Should_WriteRequestIndex_When_ItemFailsValidation()
    {
        // arrange
        var server = CreateStarWarsServer();
        var client = server.CreateClient();

        // act
        using var request = new HttpRequestMessage(HttpMethod.Post, s_url)
        {
            Content = new StringContent(
                """
                [
                  { "query": "{ hero(episode: EMPIRE) { name } }" },
                  { "query": "{ unknownField }" }
                ]
                """,
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Accept", "application/jsonl");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // assert
        body
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .OrderBy(
                result => result.TryGetProperty("requestIndex", out var index)
                    ? index.GetInt32()
                    : -1)
            .Select(result => (object?)result)
            .MatchInlineSnapshots(
            [
                """
                {
                  "requestIndex": 0,
                  "data": {
                    "hero": {
                      "name": "Luke Skywalker"
                    }
                  }
                }
                """,
                """
                {
                  "requestIndex": 1,
                  "errors": [
                    {
                      "message": "The field 'unknownField' does not exist on the type 'Query'.",
                      "locations": [
                        {
                          "line": 1,
                          "column": 3
                        }
                      ],
                      "extensions": {
                        "type": "Query",
                        "field": "unknownField",
                        "responseName": "unknownField",
                        "specifiedBy": "https://spec.graphql.org/September2025/#sec-Field-Selections"
                      }
                    }
                  ]
                }
                """
            ]);
    }

    [Fact]
    public async Task RequestBatch_Should_RefuseEntry_When_VariableBatchExceedsMaxBatchSize()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.MaxBatchSize = 2));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """
            [
              { "query": "{ hero(episode: NEW_HOPE) { name } }" },
              {
                "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
                "variables": [
                  { "episode": "NEW_HOPE" },
                  { "episode": "EMPIRE" },
                  { "episode": "JEDI" }
                ]
              }
            ]
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 117
                -------------------------->
                Status Code: BadRequest
                -------------------------->
                {"errors":[{"message":"The batch size exceeds the maximum allowed batch size of 2.","extensions":{"code":"HC0009"}}]}
                """);
    }

    [Fact]
    public async Task RequestBatch_Should_RefuseEntry_When_VariableBatchingIsDisabled()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """
            [
              { "query": "{ hero(episode: NEW_HOPE) { name } }" },
              {
                "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
                "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
              }
            ]
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 82
                -------------------------->
                Status Code: BadRequest
                -------------------------->
                {"errors":[{"message":"Invalid GraphQL Request.","extensions":{"code":"HC0009"}}]}
                """);
    }

    [Fact]
    public async Task RequestBatch_Should_ReportReasonToDiagnostics_When_VariableBatchingIsOff()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """
            [
              { "query": "{ hero(episode: NEW_HOPE) { name } }" },
              {
                "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
                "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
              }
            ]
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Collection(
            listener.Errors,
            error => Assert.Equal(
                "Variable batching is disabled. Enable it with GraphQLServerOptions.Batching.",
                error.Message),
            error => Assert.Equal("Invalid GraphQL Request.", error.Message));
    }

    [Fact]
    public async Task OperationBatch_Should_ReportReasonToDiagnostics_When_BatchingIsDisabled()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.Batching = AllowedBatching.None));

        // act
        var result = await server.PostAsync(
            """
            {
              "query": "query a { __typename } query b { __typename }"
            }
            """,
            "/graphql?batchOperations=[a,b]");

        // assert
        var diagnosticError = Assert.Single(listener.Errors);
        Assert.Equal(
            "Request batching is disabled. Enable it with GraphQLServerOptions.Batching.",
            diagnosticError.Message);
        Assert.NotNull(result.Errors);
        var responseError = Assert.Single(result.Errors);
        Assert.Equal("Invalid GraphQL Request.", responseError["message"]);
    }

    [Fact]
    public async Task OperationBatch_Should_ExecuteEachOperation_When_BatchingIsEnabled()
    {
        // arrange
        var server = CreateStarWarsServer();

        // act
        var results = await server.PostOperationAsync(
            new ClientQueryRequest
            {
                Query =
                    """
                    query a { hero(episode: NEW_HOPE) { name } }
                    query b { hero(episode: EMPIRE) { name } }
                    """
            },
            "a,b");

        // assert
        results.MatchSnapshot();
    }

    [Fact]
    public async Task OperationBatch_Should_ReportGenericError_When_OperationNamesAreInvalid()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener));

        // act
        var result = await server.PostAsync(
            """
            {
              "query": "query a { __typename } query b { __typename }"
            }
            """,
            "/graphql?batchOperations=");

        // assert
        var diagnosticError = Assert.Single(listener.Errors);
        Assert.Equal("Invalid GraphQL Request.", diagnosticError.Message);
        Assert.NotNull(result.Errors);
        var responseError = Assert.Single(result.Errors);
        Assert.Equal("Invalid GraphQL Request.", responseError["message"]);
    }

    [Fact]
    public async Task OperationBatch_Should_Refuse_When_OperationCountExceedsMaxBatchSize()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.MaxBatchSize = 1));
        var client = server.CreateClient();
        const string document =
            """
            query a { hero(episode: NEW_HOPE) { name } }
            query b { hero(episode: EMPIRE) { name } }
            """;

        // act
        using var request = CreatePostRequest(
            new Uri("http://localhost:5000/graphql?batchOperations=[a,b]"),
            $$"""{ "query": {{JsonSerializer.Serialize(document)}} }""",
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 117
                -------------------------->
                Status Code: BadRequest
                -------------------------->
                {"errors":[{"message":"The batch size exceeds the maximum allowed batch size of 1.","extensions":{"code":"HC0009"}}]}
                """);
    }

    [Fact]
    public async Task OperationBatch_Should_Refuse_When_VariableBatchExceedsMaxBatchSize()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.MaxBatchSize = 2));
        var client = server.CreateClient();
        const string document =
            """
            query a($episode: Episode!) { hero(episode: $episode) { name } }
            query b($episode: Episode!) { hero(episode: $episode) { id } }
            """;

        // act
        using var request = CreatePostRequest(
            new Uri("http://localhost:5000/graphql?batchOperations=[a,b]"),
            $$"""
            {
              "query": {{JsonSerializer.Serialize(document)}},
              "variables": [
                { "episode": "NEW_HOPE" },
                { "episode": "EMPIRE" },
                { "episode": "JEDI" }
              ]
            }
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 117
                -------------------------->
                Status Code: BadRequest
                -------------------------->
                {"errors":[{"message":"The batch size exceeds the maximum allowed batch size of 2.","extensions":{"code":"HC0009"}}]}
                """);
    }

    [Fact]
    public async Task OperationBatch_Should_Refuse_When_VariableBatchingIsDisabled()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching));
        var client = server.CreateClient();
        const string document =
            """
            query a($episode: Episode!) { hero(episode: $episode) { name } }
            query b($episode: Episode!) { hero(episode: $episode) { id } }
            """;

        // act
        using var request = CreatePostRequest(
            new Uri("http://localhost:5000/graphql?batchOperations=[a,b]"),
            $$"""
            {
              "query": {{JsonSerializer.Serialize(document)}},
              "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
            }
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Snapshot
            .Create()
            .Add(response)
            .MatchInline(
                """
                Headers:
                Vary: Accept
                Content-Type: application/graphql-response+json; charset=utf-8
                Content-Length: 82
                -------------------------->
                Status Code: BadRequest
                -------------------------->
                {"errors":[{"message":"Invalid GraphQL Request.","extensions":{"code":"HC0009"}}]}
                """);
    }

    [Fact]
    public async Task OperationBatch_Should_ReportReasonToDiagnostics_When_VariableBatchingIsOff()
    {
        // arrange
        var listener = new RecordingListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener)
                .ModifyServerOptions(o => o.Batching = AllowedBatching.RequestBatching));
        var client = server.CreateClient();
        const string document =
            """
            query a($episode: Episode!) { hero(episode: $episode) { name } }
            query b($episode: Episode!) { hero(episode: $episode) { id } }
            """;

        // act
        using var request = CreatePostRequest(
            new Uri("http://localhost:5000/graphql?batchOperations=[a,b]"),
            $$"""
            {
              "query": {{JsonSerializer.Serialize(document)}},
              "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
            }
            """,
            "application/graphql-response+json, application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Collection(
            listener.Errors,
            error => Assert.Equal(
                "Variable batching is disabled. Enable it with GraphQLServerOptions.Batching.",
                error.Message),
            error => Assert.Equal("Invalid GraphQL Request.", error.Message));
    }

    [Fact]
    public async Task Post_Should_RefuseQuery_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "{ __typename }" }""",
            "application/graphql-response+json");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(
            """{"errors":[{"message":"The specified operation kind is not allowed."}]}""",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Post_Should_ExecuteMutation_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            $$"""{ "query": {{JsonSerializer.Serialize(CreateReviewMutation)}} }""",
            "application/graphql-response+json");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            """{"data":{"createReview":{"stars":5}}}""",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task VariableBatch_Should_BeRefused_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """
            {
              "query": "query($episode: Episode!) { hero(episode: $episode) { name } }",
              "variables": [{ "episode": "NEW_HOPE" }, { "episode": "EMPIRE" }]
            }
            """,
            "application/graphql-response+json");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(
            """{"errors":[{"message":"The specified operation kind is not allowed."}]}""",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["GET", "HEAD"], response.Content.Headers.Allow);
    }

    [Fact]
    public async Task RequestBatch_Should_RefuseQueries_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            $$"""
            [
              { "query": "{ hero(episode: EMPIRE) { name } }" },
              { "query": {{JsonSerializer.Serialize(CreateReviewMutation)}} }
            ]
            """,
            "application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // assert
        body
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .OrderBy(
                result => result.TryGetProperty("requestIndex", out var index)
                    ? index.GetInt32()
                    : -1)
            .Select(result => (object?)result)
            .MatchInlineSnapshots(
            [
                """
                {
                  "requestIndex": 0,
                  "errors": [
                    {
                      "message": "The specified operation kind is not allowed."
                    }
                  ]
                }
                """,
                """
                {
                  "requestIndex": 1,
                  "data": {
                    "createReview": {
                      "stars": 5
                    }
                  }
                }
                """
            ]);
    }

    [Fact]
    public async Task OperationBatch_Should_RefuseQueries_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();
        const string document =
            """
            query a { hero(episode: NEW_HOPE) { name } }
            mutation b { createReview(episode: NEW_HOPE, review: { stars: 5 }) { stars } }
            """;

        // act
        using var request = CreatePostRequest(
            new Uri("http://localhost:5000/graphql?batchOperations=[a,b]"),
            $$"""{ "query": {{JsonSerializer.Serialize(document)}} }""",
            "application/jsonl");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // assert
        body
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .OrderBy(
                result => result.TryGetProperty("requestIndex", out var index)
                    ? index.GetInt32()
                    : -1)
            .Select(result => (object?)result)
            .MatchInlineSnapshots(
            [
                """
                {
                  "requestIndex": 0,
                  "errors": [
                    {
                      "message": "The specified operation kind is not allowed."
                    }
                  ]
                }
                """,
                """
                {
                  "requestIndex": 1,
                  "data": {
                    "createReview": {
                      "stars": 5
                    }
                  }
                }
                """
            ]);
    }

    [Fact]
    public async Task Post_Should_StreamSubscription_When_QueriesOverPostAreOff()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "subscription { onReview(episode: NEW_HOPE) { stars } }" }""",
            "text/event-stream");
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Post_Should_ExecuteQuery_When_InterceptorAllowsQueries()
    {
        // arrange
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddHttpRequestInterceptor<AllowAllRequestInterceptor>(),
            configureConventions: b => b.WithOptions(o => o.EnableQueriesOverPost = false));
        var client = server.CreateClient();

        // act
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "{ __typename }" }""",
            "application/graphql-response+json");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            """{"data":{"__typename":"Query"}}""",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(
        """
        {
          "query": "query ($id: String!) { human(id: $id) { name } }",
          "variables": { "id": "1000" }
        }
        """)]
    [InlineData(
        """
        {
          "query": "{ human(id: \"1000\") { name } }",
          "extensions": { "a": 1 }
        }
        """)]
    public async Task Post_Should_DisposeRequestDocument_When_ResponseIsCompleted(string body)
    {
        // arrange
        var listener = new RequestLifetimeListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .AddDiagnosticEventListener(_ => listener));
        var client = server.CreateClient();
        using var request = CreatePostRequest(s_url, body, "application/graphql-response+json");

        // act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);
        await listener.ResponseCompleted.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);

        // assert
        var document = listener.Request!.Variables ?? listener.Request.Extensions;
        content.MatchInlineSnapshot("""{"data":{"human":{"name":"Luke Skywalker"}}}""");
        Assert.Throws<ObjectDisposedException>(() => document!.RootElement.ValueKind);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(nameof(GraphQLRequest.Variables), 1)]
    [InlineData(nameof(GraphQLRequest.Extensions), 1)]
    [InlineData(nameof(GraphQLRequest.VariablesMemoryOwner), 1)]
    [InlineData(nameof(GraphQLRequest.ExtensionsMemoryOwner), 1)]
    public async Task Post_Should_RegisterRequestForDisposal_When_RequestHoldsResource(
        string? resource,
        int expectedRegistrations)
    {
        // arrange
        var graphQLRequest = new GraphQLRequest(Utf8GraphQLParser.Parse("{ __typename }"));
        graphQLRequest = resource switch
        {
            nameof(GraphQLRequest.Variables)
                => graphQLRequest with { Variables = JsonDocument.Parse("{}") },
            nameof(GraphQLRequest.Extensions)
                => graphQLRequest with { Extensions = JsonDocument.Parse("{}") },
            nameof(GraphQLRequest.VariablesMemoryOwner)
                => graphQLRequest with { VariablesMemoryOwner = Mock.Of<IDisposable>() },
            nameof(GraphQLRequest.ExtensionsMemoryOwner)
                => graphQLRequest with { ExtensionsMemoryOwner = Mock.Of<IDisposable>() },
            _ => graphQLRequest
        };
        var parser = new Mock<IHttpRequestParser>();
        parser
            .Setup(t => t.ParseRequestAsync(
                It.IsAny<PipeReader>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (PipeReader body, bool _, CancellationToken cancellationToken) =>
            {
                await body.CopyToAsync(Stream.Null, cancellationToken);
                return [graphQLRequest];
            });
        var listener = new RegistrationListener();
        var server = CreateStarWarsServer(
            configureServices: s => s
                .AddGraphQLServer()
                .ConfigureSchemaServices(services => services.AddSingleton(parser.Object))
                .AddDiagnosticEventListener(_ => listener));
        var client = server.CreateClient();
        using var request = CreatePostRequest(s_url, "{}", "application/graphql-response+json");

        // act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedRegistrations, listener.Registrations.Count(t => t is GraphQLRequest));
    }

    [Theory]
    [InlineData(AbortStage.SessionCreation, false)]
    [InlineData(AbortStage.SessionCreation, true)]
    [InlineData(AbortStage.DiagnosticScope, false)]
    [InlineData(AbortStage.DiagnosticScope, true)]
    public async Task Post_Should_CompleteWithoutBody_When_RequestIsAborted(
        AbortStage stage,
        bool httpOnlyEndpoint)
    {
        // arrange
        using var requestAborted = new CancellationTokenSource();
        var server = CreatePostServer(
            httpOnlyEndpoint,
            builder => builder
                .AddQueryType<NullListQuery>()
                .AddDiagnosticEventListener(_ => new AbortingListener(stage, requestAborted)),
            next => context =>
            {
                context.RequestAborted = requestAborted.Token;
                return next(context);
            });
        var client = server.CreateClient();
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "{ __typename }" }""",
            "application/graphql-response+json");

        if (stage is AbortStage.SessionCreation)
        {
            await requestAborted.CancelAsync();
        }

        // act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", content);
    }

    [Theory]
    [InlineData(AbortStage.BodyRead, false)]
    [InlineData(AbortStage.BodyRead, true)]
    [InlineData(AbortStage.Execution, false)]
    [InlineData(AbortStage.Execution, true)]
    public async Task Post_Should_CancelPendingOperation_When_RequestIsAborted(
        AbortStage stage,
        bool httpOnlyEndpoint)
    {
        // arrange
        var timeout = TimeSpan.FromSeconds(10);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var requestAborted = new CancellationTokenSource();
        var operation = new PendingOperation();
        Task? endpoint = null;
        var server = CreatePostServer(
            httpOnlyEndpoint,
            builder => builder
                .AddQueryType<PendingQuery>()
                .Services
                .AddSingleton(operation),
            next => context =>
            {
                context.RequestAborted = requestAborted.Token;

                if (stage is AbortStage.BodyRead)
                {
                    context.Features.Set(CreatePendingBody(operation));
                }

                endpoint = next(context);
                return endpoint;
            });
        var client = server.CreateClient();
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "{ pending }" }""",
            "application/graphql-response+json");

        // act
        var responseTask = client.SendAsync(request, cancellationToken);
        await operation.Started.WaitAsync(timeout, cancellationToken);
        await requestAborted.CancelAsync();
        await operation.Canceled.WaitAsync(timeout, cancellationToken);
        using var response = await responseTask.WaitAsync(timeout, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        await endpoint!.WaitAsync(timeout, cancellationToken);

        // assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Post_Should_CompleteRequest_When_ResultCleanupIsCanceled(
        bool httpOnlyEndpoint)
    {
        // arrange
        var listener = new CanceledCleanupListener();
        Task? endpoint = null;
        var server = CreatePostServer(
            httpOnlyEndpoint,
            builder => builder
                .AddQueryType<NullListQuery>()
                .AddDiagnosticEventListener(_ => listener),
            next => context => endpoint = next(context));
        var client = server.CreateClient();
        using var request = CreatePostRequest(
            s_url,
            """{ "query": "{ nullValues }" }""",
            "application/graphql-response+json");

        // act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);
        await endpoint!;

        // assert
        Assert.True(listener.CleanupRan);
        content.MatchInlineSnapshot("""{"data":{"nullValues":[null,"abc",null]}}""");
    }

    [Theory]
    [InlineData(nameof(IHttpRequestFeature.Method), false, "")]
    [InlineData(nameof(IHttpRequestFeature.Method), true, "")]
    [InlineData(nameof(IHttpRequestFeature.Headers), false, "Accept")]
    [InlineData(nameof(IHttpRequestFeature.Headers), true, "Accept")]
    public async Task Endpoint_Should_CompleteRequest_When_RequestFeatureAccessIsCanceled(
        string canceledProperty,
        bool httpOnlyEndpoint,
        string expectedVary)
    {
        // arrange
        var endpoint = CreatePostEndpoint(httpOnlyEndpoint);
        var request = new Mock<IHttpRequestFeature>();
        request.SetupGet(t => t.Path).Returns("/graphql");

        if (canceledProperty is nameof(IHttpRequestFeature.Method))
        {
            request.SetupGet(t => t.Method).Throws<OperationCanceledException>();
        }
        else
        {
            request.SetupGet(t => t.Method).Returns(HttpMethods.Post);
            request.SetupGet(t => t.Headers).Throws<OperationCanceledException>();
        }

        var context = new DefaultHttpContext();
        context.Features.Set(request.Object);

        // act
        await endpoint(context);

        // assert
        Assert.Equal(expectedVary, context.Response.Headers.Vary.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Endpoint_Should_ReturnCompletedTask_When_ResponseFeatureAccessIsCanceled(
        bool httpOnlyEndpoint)
    {
        // arrange
        var endpoint = CreatePostEndpoint(httpOnlyEndpoint);
        var response = new Mock<IHttpResponseFeature>();
        response.SetupGet(t => t.Headers).Throws<OperationCanceledException>();
        var context = CreateJsonPostContext();
        context.Features.Set(response.Object);

        // act
        var task = endpoint(context);

        // assert
        Assert.Equal(TaskStatus.RanToCompletion, task.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_Should_ReturnFaultedTask_When_ResponseFeatureAccessFails(
        bool httpOnlyEndpoint)
    {
        // arrange
        var endpoint = CreatePostEndpoint(httpOnlyEndpoint);
        var response = new Mock<IHttpResponseFeature>();
        response.SetupGet(t => t.Headers).Throws<InvalidOperationException>();
        var context = CreateJsonPostContext();
        context.Features.Set(response.Object);

        // act
        var task = endpoint(context);

        // assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_Should_PropagateCancellation_When_MiddlewareIsCalledDirectly(
        bool customMiddleware)
    {
        // arrange
        await using var services = CreateNullListServices();
        using var executor = HttpRequestExecutorProxy.Create(
            services,
            ISchemaDefinition.DefaultName);
        var options = new GraphQLServerOptions();
        HttpPostMiddlewareBase middleware = customMiddleware
            ? new CustomPostMiddleware(executor, options)
            : new HttpPostMiddleware(_ => Task.CompletedTask, executor, options);
        var context = CreateJsonPostContext();
        context.RequestAborted = new CancellationToken(canceled: true);

        // act
        var exception = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        // assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    private TestServer CreatePostServer(
        bool httpOnlyEndpoint,
        Action<IRequestExecutorBuilder> configureBuilder,
        Func<HttpRequestDelegate, HttpRequestDelegate> middleware)
        => ServerFactory.Create(
            services => configureBuilder(services.AddRouting().AddGraphQLServer()),
            app => app
                .Use(middleware)
                .UseRouting()
                .UseEndpoints(endpoints =>
                {
                    if (httpOnlyEndpoint)
                    {
                        endpoints.MapGraphQLHttp();
                    }
                    else
                    {
                        endpoints.MapGraphQL();
                    }
                }));

    private HttpRequestDelegate CreatePostEndpoint(bool httpOnlyEndpoint)
    {
        var server = CreatePostServer(
            httpOnlyEndpoint,
            builder => builder.AddQueryType<NullListQuery>(),
            next => next);
        var dataSource = server.Services.GetRequiredService<EndpointDataSource>();
        return Assert.Single(dataSource.Endpoints).RequestDelegate!;
    }

    private static IRequestBodyPipeFeature CreatePendingBody(PendingOperation operation)
    {
        var reader = new Mock<PipeReader>();
        reader
            .Setup(t => t.ReadAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                await operation.WaitAsync(cancellationToken);
                return default;
            });
        return Mock.Of<IRequestBodyPipeFeature>(t => t.Reader == reader.Object);
    }

    private static ServiceProvider CreateNullListServices()
        => new ServiceCollection()
            .AddGraphQLServer()
            .AddQueryType<NullListQuery>()
            .Services
            .BuildServiceProvider();

    private static DefaultHttpContext CreateJsonPostContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/graphql";
        context.Request.ContentType = "application/json";
        return context;
    }

    private static HttpRequestMessage CreatePostRequest(Uri url, string body, string acceptHeader)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Accept", acceptHeader);

        return request;
    }

    public sealed class AllowAllRequestInterceptor : DefaultHttpRequestInterceptor
    {
        public override async ValueTask OnCreateAsync(
            HttpContext context,
            IRequestExecutor requestExecutor,
            OperationRequestBuilder requestBuilder,
            CancellationToken cancellationToken)
        {
            await base.OnCreateAsync(context, requestExecutor, requestBuilder, cancellationToken);
            requestBuilder.SetFlags(RequestFlags.AllowAll);
        }
    }

    public class ErrorRequestInterceptor : DefaultHttpRequestInterceptor
    {
        public override ValueTask OnCreateAsync(
            HttpContext context,
            IRequestExecutor requestExecutor,
            OperationRequestBuilder requestBuilder,
            CancellationToken cancellationToken)
        {
            throw new GraphQLException("MyCustomError");
        }
    }

    public class TestListener : ServerDiagnosticEventListener
    {
        public bool Triggered { get; set; }

        public override IDisposable ExecuteHttpRequest(HttpContext context, HttpRequestKind kind)
        {
            Triggered = true;
            return EmptyScope;
        }
    }

    public sealed class RequestLifetimeListener : ServerDiagnosticEventListener
    {
        private readonly TaskCompletionSource _responseCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GraphQLRequest? Request { get; private set; }

        public Task ResponseCompleted => _responseCompleted.Task;

        public override IDisposable ExecuteHttpRequest(HttpContext context, HttpRequestKind kind)
        {
            // completion callbacks run in reverse order, so this one runs after the callback
            // that disposes the request
            context.Response.OnCompleted(() =>
            {
                _responseCompleted.TrySetResult();
                return Task.CompletedTask;
            });
            return EmptyScope;
        }

        public override void StartSingleRequest(HttpContext context, GraphQLRequest request)
            => Request = request;
    }

    public enum AbortStage
    {
        SessionCreation,
        DiagnosticScope,
        BodyRead,
        Execution
    }

    public sealed class AbortingListener(AbortStage stage, CancellationTokenSource requestAborted)
        : ServerDiagnosticEventListener
    {
        public override IDisposable ExecuteHttpRequest(HttpContext context, HttpRequestKind kind)
        {
            if (stage is AbortStage.DiagnosticScope)
            {
                requestAborted.Cancel();
                requestAborted.Token.ThrowIfCancellationRequested();
            }

            return EmptyScope;
        }
    }

    public sealed class PendingOperation
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _canceled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Canceled => _canceled.Task;

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            _started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _canceled.TrySetResult();
                throw;
            }
        }
    }

    public sealed class PendingQuery
    {
        public async Task<string> GetPendingAsync(
            [Service] PendingOperation operation,
            CancellationToken cancellationToken)
        {
            await operation.WaitAsync(cancellationToken);
            return "completed";
        }
    }

    public sealed class CanceledCleanupListener : ServerDiagnosticEventListener
    {
        public bool CleanupRan { get; private set; }

        public override IDisposable FormatHttpResponse(HttpContext context, OperationResult result)
        {
            result.RegisterForCleanup(CancelCleanupAsync);
            return EmptyScope;
        }

        private async ValueTask CancelCleanupAsync()
        {
            await Task.Yield();
            CleanupRan = true;
            new CancellationToken(canceled: true).ThrowIfCancellationRequested();
        }
    }

    private sealed class CustomPostMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions options)
        : HttpPostMiddlewareBase(_ => Task.CompletedTask, executor, options);

    public sealed class RegistrationListener : ServerDiagnosticEventListener
    {
        public List<object> Registrations { get; } = [];

        public override IDisposable ExecuteHttpRequest(HttpContext context, HttpRequestKind kind)
        {
            var feature = context.Features.Get<IHttpResponseFeature>()!;
            context.Features.Set<IHttpResponseFeature>(
                new RecordingResponseFeature(feature, Registrations));
            return EmptyScope;
        }
    }

    private sealed class RecordingResponseFeature(
        IHttpResponseFeature inner,
        List<object> registrations)
        : IHttpResponseFeature
    {
        public int StatusCode
        {
            get => inner.StatusCode;
            set => inner.StatusCode = value;
        }

        public string? ReasonPhrase
        {
            get => inner.ReasonPhrase;
            set => inner.ReasonPhrase = value;
        }

        public IHeaderDictionary Headers
        {
            get => inner.Headers;
            set => inner.Headers = value;
        }

        [Obsolete("Use IHttpResponseBodyFeature.Stream instead.")]
        public Stream Body
        {
            get => inner.Body;
            set => inner.Body = value;
        }

        public bool HasStarted => inner.HasStarted;

        public void OnStarting(Func<object, Task> callback, object state)
            => inner.OnStarting(callback, state);

        public void OnCompleted(Func<object, Task> callback, object state)
        {
            registrations.Add(state);
            inner.OnCompleted(callback, state);
        }
    }

    public class NullListQuery
    {
        public List<string?> NullValues => [null, "abc", null];
    }

    public sealed class RecordingListener : ServerDiagnosticEventListener
    {
        public List<IError> Errors { get; } = [];

        public override void HttpRequestError(HttpContext context, IError error)
            => Errors.Add(error);
    }
}
