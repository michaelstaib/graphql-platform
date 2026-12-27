using System.Text;
using System.Text.Json.Nodes;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Execution.Nodes.Serialization;
using HotChocolate.Fusion.Policies;
using HotChocolate.Fusion.Types;
using Microsoft.Extensions.ObjectPool;

namespace HotChocolate.Fusion.Execution.Results;

/// <summary>
/// Covers which lookups the plan analysis links. In the plan of the query, the products lookup
/// and the inventory lookup of the reviewed products have the same targets.
/// </summary>
public sealed class EntityReuseCandidateMapTests : FusionTestBase
{
    private const string Product = "$.topProducts.reviews.product";
    private const string NestedProduct = "$.topProducts.reviews.product.reviews.product";
    private const int TopProductsId = 1;
    private const int ReviewsLookupId = 2;
    private const int ProductsLookupId = 4;
    private const int InventoryLookupId = 5;

    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        # name: products
        extend schema @link(url: "https://specs.apollo.dev/federation/v2.7", import: ["@key"])

        type Query {
          topProducts: [Product!]!
        }

        type Product @key(fields: "upc") {
          upc: String!
          name: String!
          price: Int!
          weight: Int!
        }
        """,
        """
        # name: inventory
        extend schema @link(
          url: "https://specs.apollo.dev/federation/v2.7"
          import: ["@external", "@key", "@requires"]
        )

        type Product @key(fields: "upc") {
          upc: String! @external
          price: Int! @external
          weight: Int! @external
          inStock: Boolean!
          shippingEstimate: Int @requires(fields: "price weight")
        }
        """,
        """
        # name: reviews
        extend schema @link(
          url: "https://specs.apollo.dev/federation/v2.7"
          import: ["@external", "@key"]
        )

        type Product @key(fields: "upc") {
          upc: String! @external
          reviews: [Review!]!
        }

        type Review @key(fields: "id") {
          id: ID!
          product: Product
        }
        """);

    [Fact]
    public void Create_Should_LinkLookups_When_PreviousLookupFillsKeyOfSameTargets()
    {
        // arrange
        var plan = ParsePlan(CreatePlan());

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.Same(previous, candidates.PreviousLookup);
        Assert.True(previous.IsPreviousLookup);
        Assert.Null(previous.PreviousLookup);
        Assert.False(candidates.IsPreviousLookup);
    }

    [Theory]
    [InlineData("upc")]
    [InlineData("price")]
    public void Create_Should_NotLinkLookups_When_AnotherNodeWritesKeyField(string fieldName)
    {
        // arrange
        var document = CreatePlan();
        var node = AddCopy(document, TopProductsId, copyId: 20);
        node["operation"]!["document"] =
            $"{{ topProducts {{ reviews {{ product {{ {fieldName} }} }} }} }}";
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Create_Should_ShareTargetsOnly_When_NoOtherNodeCanReplaceTheirValues(
        bool hasOtherWriter)
    {
        // arrange
        var document = CreatePlan();

        if (hasOtherWriter)
        {
            var node = AddCopy(document, TopProductsId, copyId: 20);
            node["operation"]!["document"] = "{ topProducts { reviews { product { name } } } }";
        }

        var plan = ParsePlan(document);

        // act
        var (_, candidates) = GetCandidates(plan);

        // assert
        // The first layout describes the targets.
        Assert.Equal(!hasOtherWriter, candidates.Layouts[0].CanShareTargets);
    }

    [Fact]
    public void Create_Should_NotLinkLookups_When_SameBatchWritesKeyFieldTwice()
    {
        // arrange
        var document = CreatePlan();
        AddToBatch(GetNode(document, ProductsLookupId), batchId: 40);
        AddCopy(document, ProductsLookupId, copyId: 21);
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Fact]
    public void Create_Should_NotLinkLookups_When_PreviousLookupDoesNotReuseKeyField()
    {
        // arrange
        var document = CreatePlan();
        GetNode(document, ProductsLookupId)["resultSelectionSet"] = "{ name price }";
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Fact]
    public void Create_Should_NotLinkLookups_When_LookupDoesNotDependOnTheOther()
    {
        // arrange
        var document = CreatePlan();
        var dependencies = GetNode(document, InventoryLookupId)["dependencies"]!.AsArray();
        dependencies.Remove(dependencies.Single(t => t!.GetValue<int>() == ProductsLookupId));
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Theory]
    [InlineData(ProductsLookupId)]
    [InlineData(InventoryLookupId)]
    public void Create_Should_NotLinkLookups_When_OneLookupHasNoLayouts(int lookupId)
    {
        // arrange
        // The keys of a lookup with a list requirement are not compared by their raw values.
        var document = CreatePlan();
        GetNode(document, lookupId)["requirements"]![0]!["type"] = "[String!]";
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.Equal(lookupId == ProductsLookupId, previous.Layouts.IsEmpty);
        Assert.Equal(lookupId == InventoryLookupId, candidates.Layouts.IsEmpty);
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Fact]
    public void Create_Should_LinkLookups_When_BatchedLookupsHaveSameTargets()
    {
        // arrange
        var document = CreateNestedPlan();
        SetTargets(GetNode(document, ProductsLookupId), batchId: 40, Product, NestedProduct);
        SetTargets(GetNode(document, InventoryLookupId), batchId: 50, Product, NestedProduct);
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.Same(previous, candidates.PreviousLookup);
        Assert.True(previous.IsPreviousLookup);
    }

    [Theory]
    [InlineData(NestedProduct, Product)]
    [InlineData(Product)]
    public void Create_Should_NotLinkLookups_When_TargetsDiffer(params string[] inventoryTargets)
    {
        // arrange
        var document = CreateNestedPlan();
        SetTargets(GetNode(document, ProductsLookupId), batchId: 40, Product, NestedProduct);
        SetTargets(GetNode(document, InventoryLookupId), batchId: 50, inventoryTargets);
        var plan = ParsePlan(document);

        // act
        var (previous, candidates) = GetCandidates(plan);

        // assert
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
    }

    [Fact]
    public void Create_Should_KeepLookupsUnlinked_When_LinkedPlanSharesOperation()
    {
        // arrange
        var document = CreateNestedPlan();
        SetTargets(GetNode(document, ProductsLookupId), batchId: 40, Product, NestedProduct);
        SetTargets(GetNode(document, InventoryLookupId), batchId: 50, NestedProduct, Product);
        var plan = ParsePlan(document);
        SetTargets(GetNode(document, InventoryLookupId), batchId: 50, Product, NestedProduct);
        var linkedPlan = ParsePlan(document);

        // act
        var sharingPlan = OperationPlan.Create(
            "sharing-plan",
            plan.Operation,
            linkedPlan.RootNodes,
            linkedPlan.AllNodes,
            deliveryGroups: [],
            incrementalPlans: [],
            policies: PolicyPlan.Empty,
            searchSpace: 0,
            expandedNodes: 0);

        // assert
        var (previous, candidates) = GetCandidates(plan);
        var (sharingPrevious, sharingCandidates) = GetCandidates(sharingPlan);
        Assert.False(previous.IsPreviousLookup);
        Assert.Null(candidates.PreviousLookup);
        Assert.Same(sharingPrevious, sharingCandidates.PreviousLookup);
    }

    private static (EntityReuseCandidateList Previous, EntityReuseCandidateList Candidates)
        GetCandidates(OperationPlan plan)
    {
        var map = plan.EntityReuseCandidateMap;
        var previous = map?.GetCandidates(ProductsLookupId);
        var candidates = map?.GetCandidates(InventoryLookupId);
        Assert.NotNull(previous);
        Assert.NotNull(candidates);
        return (previous, candidates);
    }

    private static JsonNode CreatePlan()
    {
        var plan = PlanOperation(
            s_schema,
            """
            {
              topProducts {
                name
                inStock
                shippingEstimate
                reviews {
                  product {
                    name
                    inStock
                    shippingEstimate
                  }
                }
              }
            }
            """);
        return JsonNode.Parse(new JsonOperationPlanFormatter().Format(plan))!;
    }

    // Creates the plan of a query that selects the same fields of the products one level deeper,
    // where the reviews lookup fetches both levels.
    private static JsonNode CreateNestedPlan()
    {
        var document = CreatePlan();
        document["operation"]!["document"] =
            """
            {
              topProducts {
                upc name price weight inStock shippingEstimate
                reviews {
                  product {
                    upc name price weight inStock shippingEstimate
                    reviews {
                      product {
                        upc name price weight inStock shippingEstimate
                      }
                    }
                  }
                }
              }
            }
            """;
        GetNode(document, ReviewsLookupId)["operation"]!["document"] =
            """
            query($representations: [_Any!]!) {
              _entities(representations: $representations) {
                ... on Product {
                  reviews { product { upc reviews { product { upc } } } }
                }
              }
            }
            """;
        return document;
    }

    private static OperationPlan ParsePlan(JsonNode document)
    {
        var compiler = new OperationCompiler(
            s_schema,
            new DefaultObjectPool<OrderedDictionary<string, List<FieldSelectionNode>>>(
                new DefaultPooledObjectPolicy<OrderedDictionary<string, List<FieldSelectionNode>>>()));
        var parser = new JsonOperationPlanParser(compiler, TestPolicyResolver.Create());
        return parser.Parse(Encoding.UTF8.GetBytes(document.ToJsonString()));
    }

    private static JsonObject GetNode(JsonNode document, int id)
        => document["nodes"]!.AsArray().Single(t => t!["id"]!.GetValue<int>() == id)!.AsObject();

    private static JsonObject AddCopy(JsonNode document, int id, int copyId)
    {
        var copy = GetNode(document, id).DeepClone().AsObject();
        copy["id"] = copyId;
        document["nodes"]!.AsArray().Add((JsonNode)copy);
        return copy;
    }

    private static void SetTargets(JsonObject node, int batchId, params string[] targets)
    {
        node.Remove("target");
        node["targets"] = new JsonArray([.. targets.Select(t => (JsonNode?)t)]);

        foreach (var requirement in node["requirements"]!.AsArray())
        {
            requirement!["path"] = targets[0];
        }

        AddToBatch(node, batchId);
    }

    private static void AddToBatch(JsonObject node, int batchId)
    {
        node["type"] = "ApolloOperationBatch";
        node["batchingGroupId"] = batchId;
    }
}
