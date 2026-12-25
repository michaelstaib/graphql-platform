using System.Text;
using System.Text.Json;
using HotChocolate.Transport;
using HotChocolate.Transport.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion;

public sealed class InterfaceObjectUpgradeTests : FusionTestBase
{
    private const string SchemaA =
        """
        type Query {
          mediaById(id: ID!): Media @lookup
        }

        interface Media {
          id: ID!
          credits: Credits!
          tags: [String!]!
        }

        type Credits {
          director: String!
        }

        type Book implements Media @key(fields: "id") {
          id: ID!
          credits: Credits!
          tags: [String!]!
        }

        type Movie implements Media @key(fields: "id") {
          id: ID!
          credits: Credits!
          tags: [String!]!
        }
        """;

    private const string SchemaB =
        """
        type Query {
          trendingMedia: [Media!]!
          mediaByKey(id: ID!): Media @lookup @internal
        }

        type Media @interfaceObject @key(fields: "id") {
          id: ID!
          views: Int!
        }
        """;

    private const string SchemaBWithStats =
        """
        type Query {
          featuredMedia: Media
          mediaByKey(id: ID!): Media @lookup @internal
        }

        type Media @interfaceObject @key(fields: "id") {
          id: ID!
          stats: Stats
        }

        type Stats @key(fields: "id") {
          id: ID!
          views: Int!
        }
        """;

    private const string SchemaC =
        """
        type Query {
          statsById(id: ID!): Stats @lookup @internal
        }

        type Stats @key(fields: "id") {
          id: ID!
          rating: Int!
        }
        """;

    [Fact]
    public async Task Upgrade_Should_CompleteObjectField_When_StandInLeftItUndefined()
    {
        // arrange
        using var serverA = CreateSourceSchema("A", SchemaA);
        using var serverB = CreateSourceSchema("B", SchemaB);

        using var gateway = await CreateCompositeSchemaAsync(
        [
            ("A", serverA),
            ("B", serverB)
        ]);

        using var client = GraphQLHttpClient.Create(gateway.CreateClient());

        var request = new OperationRequest(
            """
            query testQuery {
              trendingMedia {
                __typename
                views
                credits {
                  director
                }
              }
            }
            """);

        // act
        using var result = await client.PostAsync(
            request,
            new Uri("http://localhost:5000/graphql"),
            TestContext.Current.CancellationToken);

        // assert
        await MatchSnapshotAsync(gateway, request, result);
    }

    [Fact]
    public async Task Upgrade_Should_CompleteListField_When_StandInLeftItUndefined()
    {
        // arrange
        using var serverA = CreateSourceSchema("A", SchemaA);
        using var serverB = CreateSourceSchema("B", SchemaB);

        using var gateway = await CreateCompositeSchemaAsync(
        [
            ("A", serverA),
            ("B", serverB)
        ]);

        using var client = GraphQLHttpClient.Create(gateway.CreateClient());

        var request = new OperationRequest(
            """
            query testQuery {
              trendingMedia {
                __typename
                views
                tags
              }
            }
            """);

        // act
        using var result = await client.PostAsync(
            request,
            new Uri("http://localhost:5000/graphql"),
            TestContext.Current.CancellationToken);

        // assert
        await MatchSnapshotAsync(gateway, request, result);
    }

    [Fact]
    public async Task Upgrade_Should_KeepObjectField_When_ResponseIsIndented()
    {
        // arrange
        using var serverA = CreateSourceSchema("A", SchemaA);
        using var serverB = CreateSourceSchema("B", SchemaBWithStats);

        using var gateway = await CreateCompositeSchemaAsync(
            [
                ("A", serverA),
                ("B", serverB)
            ],
            configureGatewayBuilder: b => b.AddHttpResponseFormatter(indented: true),
            includeOperationPlan: false);

        // act
        var body = await PostAsync(gateway, "{ featuredMedia { __typename stats { views } } }");

        // assert
        body.MatchInlineSnapshot(
            """
            {
              "data": {
                "featuredMedia": {
                  "__typename": "Book",
                  "stats": {
                    "views": 123
                  }
                }
              }
            }
            """);
    }

    [Fact]
    public async Task Upgrade_Should_CompleteKeptObjectField_When_LookupsRunAfterUpgrade()
    {
        // arrange
        using var serverA = CreateSourceSchema("A", SchemaA);
        using var serverB = CreateSourceSchema("B", SchemaBWithStats);
        using var serverC = CreateSourceSchema("C", SchemaC);

        using var gateway = await CreateCompositeSchemaAsync(
            [
                ("A", serverA),
                ("B", serverB),
                ("C", serverC)
            ],
            includeOperationPlan: false);

        // act
        // The rating is only selected on books, so its lookup needs the concrete type first.
        var body = await PostAsync(
            gateway,
            "{ featuredMedia { stats { views } ... on Book { stats { rating } } } }");

        // assert
        body.MatchInlineSnapshot(
            """
            {"data":{"featuredMedia":{"stats":{"views":123,"rating":123}}}}
            """);
    }

    private static async Task<string> PostAsync(Gateway gateway, string query)
    {
        using var client = gateway.CreateClient();
        using var content = new StringContent(
            JsonSerializer.Serialize(new { query }),
            Encoding.UTF8,
            "application/json");
        using var response = await client.PostAsync(
            "http://localhost:5000/graphql",
            content,
            TestContext.Current.CancellationToken);

        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }
}
