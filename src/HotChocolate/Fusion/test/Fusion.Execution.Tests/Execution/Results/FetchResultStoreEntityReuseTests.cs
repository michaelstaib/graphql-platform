using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Execution.Errors;
using HotChocolate.Fusion.Execution.ApolloFederation;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Language;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution.Results;

/// <summary>
/// Covers the entity reuse of a lookup whose targets are matched to the producers on the raw
/// bytes of their key values: the targets are the <c>foos</c> and the producers are the
/// <c>bars</c> of one result.
/// </summary>
public sealed class FetchResultStoreEntityReuseTests : FusionTestBase
{
    private const string OperationText =
        """
        {
          foos { key code flag name }
          bars { key code flag name }
          others { name flag code key }
        }
        """;

    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        # name: test
        type Query {
          foos: [Foo]
          bars: [Foo]
          others: [Foo]
        }

        type Foo {
          key: String
          code: Int
          flag: Boolean
          name: String
        }
        """);

    private const string FoosWithDifferentFlags =
        """
        {"key":"a","code":null,"flag":true,"name":null},
        {"key":"a","code":null,"flag":false,"name":null}
        """;

    private const string BarsWithDifferentFlags =
        """
        {"key":"a","code":1,"flag":true,"name":"is-true"},
        {"key":"a","code":1,"flag":false,"name":"is-false"},
        {"key":"b","code":2,"flag":true,"name":"bar-b"}
        """;

    private static readonly SelectionPath s_foos = SelectionPath.Root.AppendField("foos");
    private static readonly SelectionPath s_bars = SelectionPath.Root.AppendField("bars");
    private static readonly SelectionPath s_others = SelectionPath.Root.AppendField("others");

    [Fact]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_ProducersHoldSameKey()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"b","code":2,"flag":true,"name":null},
            {"key":"a","code":3,"flag":false,"name":null}
            """,
            bars:
            """
            {"key":"b","code":7,"flag":true,"name":"bar-b"},
            {"key":"a","code":8,"flag":true,"name":"bar-a"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"bar-a"},{"key":"b","code":2,"flag":true,"name":"bar-b"},{"key":"a","code":3,"flag":false,"name":"bar-a"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_ProducersHoldSameCompositeKey()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"a","code":2,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":null},
            {"key":"b","code":1,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"b","code":1,"flag":true,"name":"b-1-true"},
            {"key":"a","code":1,"flag":false,"name":"a-1-false"},
            {"key":"a","code":2,"flag":true,"name":"a-2-true"},
            {"key":"a","code":1,"flag":true,"name":"a-1-true"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code", "flag"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(4, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"a-1-true"},{"key":"a","code":2,"flag":true,"name":"a-2-true"},{"key":"a","code":1,"flag":false,"name":"a-1-false"},{"key":"b","code":1,"flag":true,"name":"b-1-true"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepUnmatchedTarget_When_LastKeyValueOfCompositeKeyDiffers()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"a-1-true"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code", "flag"], out var reusedCount);

        // assert
        Assert.Equal(1, reusedCount);
        Assert.Equal(
            """
            {"__fusion_1_key":"a","__fusion_1_code":1,"__fusion_1_flag":false}
            """,
            Assert.Single(remaining));
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"a-1-true"},{"key":"a","code":1,"flag":false,"name":null}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchOnTokenType_When_KeyValuesHaveNoBytes()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"b","code":2,"flag":false,"name":null},
            {"key":"c","code":3,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"x","code":7,"flag":false,"name":"is-false"},
            {"key":"y","code":8,"flag":true,"name":"is-true"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["flag"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"is-true"},{"key":"b","code":2,"flag":false,"name":"is-false"},{"key":"c","code":3,"flag":true,"name":"is-true"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_CompareRawBytes_When_KeysHoldEscapes()
    {
        // arrange
        // The first and the third target have the key of the producer in two escaped forms.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a\"b","code":1,"flag":true,"name":null},
            {"key":"a\\b","code":2,"flag":true,"name":null},
            {"key":"a\u0022b","code":3,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"a\"b","code":7,"flag":true,"name":"quote"},
            {"key":"a\\b","code":8,"flag":true,"name":"backslash"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            {"__fusion_1_key":"a\u0022b"}
            """,
            Assert.Single(remaining));
        Assert.Equal(
            """
            [{"key":"a\"b","code":1,"flag":true,"name":"quote"},{"key":"a\\b","code":2,"flag":true,"name":"backslash"},{"key":"a\u0022b","code":3,"flag":true,"name":null}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_SkipTarget_When_NonNullKeyIsNull()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":null,"code":1,"flag":true,"name":null},
            {"key":"a","code":2,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":null,"code":7,"flag":true,"name":"no-key"},
            {"key":"a","code":8,"flag":true,"name":"bar-a"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount, nonNullKeys: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        Assert.Equal(
            """
            [{"key":null,"code":1,"flag":true,"name":null},{"key":"a","code":2,"flag":true,"name":"bar-a"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepTarget_When_NullableKeyIsNull()
    {
        // arrange
        // A producer whose key is null does not produce.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":null,"code":1,"flag":true,"name":null},
            {"key":"a","code":2,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":null,"code":7,"flag":true,"name":"no-key"},
            {"key":"a","code":8,"flag":true,"name":"bar-a"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Equal(1, reusedCount);
        Assert.Equal(
            """
            {"__fusion_1_key":null}
            """,
            Assert.Single(remaining));
        Assert.Equal(
            """
            [{"key":null,"code":1,"flag":true,"name":null},{"key":"a","code":2,"flag":true,"name":"bar-a"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillFromPartlyNullKey_When_CompositeKeyHoldsOneValue()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"a","code":1,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"a-1"},
            {"key":"a","code":null,"flag":true,"name":"a-null"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":null,"flag":true,"name":"a-null"},{"key":"a","code":1,"flag":true,"name":"a-1"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillFromFirstProducer_When_ProducersShareAKey()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"a","code":7,"flag":true,"name":"first"},
            {"key":"a","code":8,"flag":true,"name":"second"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"first"}]
            """,
            scenario.RenderFoos());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_ManyProducersHoldLongKeys(int keyCount)
    {
        // arrange
        // 500 producers with keys of about 40 bytes make the key buffer and the key table grow.
        const int count = 500;
        var foos = new StringBuilder();
        var bars = new StringBuilder();
        var expected = new StringBuilder("[");

        for (var i = 0; i < count; i++)
        {
            var separator = i == 0 ? "" : ",";
            var key = $"entity-key-with-a-rather-long-value-{i:D5}";
            var target = (i * 7) % count;
            var targetKey = $"entity-key-with-a-rather-long-value-{target:D5}";
            bars.Append($$"""{{separator}}{"key":"{{key}}","code":{{i}},"flag":{{(i % 2 == 0 ? "true" : "false")}},"name":"bar-{{i}}"}""");
            foos.Append($$"""{{separator}}{"key":"{{targetKey}}","code":{{target}},"flag":{{(target % 2 == 0 ? "true" : "false")}},"name":null}""");
            expected.Append($$"""{{separator}}{"key":"{{targetKey}}","code":{{target}},"flag":{{(target % 2 == 0 ? "true" : "false")}},"name":"bar-{{target}}"}""");
        }

        expected.Append(']');
        using var scenario = Scenario.Create(foos.ToString(), bars.ToString());
        string[] keyFields = keyCount == 1 ? ["key"] : ["key", "code", "flag"];

        // act
        var remaining = scenario.CreateVariableValueSets(keyFields, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(count, reusedCount);
        Assert.Equal(expected.ToString(), scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillTargets_When_StoreIsReusedForSecondRequest()
    {
        // arrange
        const string foos =
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"b","code":2,"flag":true,"name":null}
            """;
        const string bars =
            """
            {"key":"b","code":7,"flag":true,"name":"bar-b"},
            {"key":"a","code":8,"flag":true,"name":"bar-a"}
            """;
        using var scenario = Scenario.Create(foos, bars);
        scenario.CreateVariableValueSets(["key", "code"], out _);

        // act
        scenario.Restart(foos, bars);
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"bar-a"},{"key":"b","code":2,"flag":true,"name":"bar-b"}]
            """,
            scenario.RenderFoos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_PreviousLookupFilledKey(
        bool linked)
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"flag":false,"name":"bar-b"},
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code", "flag"]);
        var candidates = scenario.CreateCandidates(
            ["key", "code", "flag"],
            ["name"],
            linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":false,"name":"bar-b"}
                """,
                """
                {"key":"a","code":1,"flag":true,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":false,"name":"bar-b"}
                """
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_FillFromFirstProducer_When_PreviousLookupSkippedIt(
        bool linked)
    {
        // arrange
        // Both bars have the same key, but the first one has no name for the previous lookup.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":"second"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code", "name"]);
        var candidates = scenario.CreateCandidates(
            ["key", "code"],
            ["flag"],
            linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"second"}
                """,
                """
                {"key":"a","code":1,"flag":true,"name":"second"}
                """
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_FillFromSameProducer_When_ReusedKeyValuesDiffer(
        bool linked)
    {
        // arrange
        // The previous lookup skips the first bar, so the foo has the code of the second one.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":null,"name":"first"},
            {"key":"a","code":2,"flag":true,"name":"second"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code", "flag"]);
        var candidates = scenario.CreateCandidates(
            ["key", "code"],
            ["name"],
            linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":2,"flag":true,"name":"second"}
                """,
                """
                {"key":"a","code":2,"flag":true,"name":"second"}
                """
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_SkipTarget_When_PreviousLookupSkippedNullKey(
        bool linked)
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":null,"code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code", "flag"]);
        var candidates = scenario.CreateCandidates(
            ["key", "code"],
            ["name"],
            linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _, nonNullKeys: true);

        // act
        var remaining = scenario.CreateVariableValueSets(
            candidates,
            out var reusedCount,
            nonNullKeys: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":null,"code":null,"flag":null,"name":null}
                """,
                """
                {"key":"a","code":1,"flag":true,"name":"bar-a"}
                """
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_PreviousLookupFilledSingleKey(
        bool linked)
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"flag":false,"name":"bar-b"},
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["code"], ["name"], linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":"bar-b"}
                """,
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":"bar-b"}
                """
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_KeepTargets_When_PreviousProducerHoldsNoValue(
        bool linked)
    {
        // arrange
        // The second bar fills the code for the previous lookup, but it has no name.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"bar-a"},
            {"key":"b","code":2,"flag":true,"name":null}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(
            ["key", "code"],
            ["name"],
            linked ? previous : null);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Equal(1, reusedCount);
        remaining.MatchInlineSnapshots(
            [
                """
                {"__fusion_1_key":"b","__fusion_1_code":2}
                """
            ]);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":null}
                """,
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":null}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchOneTargetPerPreviousProducer_When_LookupIsLinked()
    {
        // arrange
        // The plan analysis never links these lookups, because the previous one does not fill the
        // flag. The name of the second foo shows that its own key is not matched again.
        using var scenario = Scenario.Create(FoosWithDifferentFlags, BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-true"}
                """
            ]);
    }

    [Theory]
    [InlineData("a", "b", false)]
    [InlineData("a", "b", true)]
    [InlineData("key-longer-than-8-bytes-a", "key-longer-than-8-bytes-b", false)]
    [InlineData("key-longer-than-8-bytes-a", "key-longer-than-8-bytes-b", true)]
    public void CreateVariableValueSets_Should_MatchOneTargetPerPreviousProducer_When_KeyIsShortOrLong(
        string firstKey,
        string secondKey,
        bool isCompositeKey)
    {
        // arrange
        // The plan analysis never links these lookups, because the previous one does not match the
        // key. The name of the second foo shows that its own key is not matched again.
        using var scenario = Scenario.Create(
            foos:
            $$"""
            {"key":"{{firstKey}}","code":1,"flag":null,"name":null},
            {"key":"{{secondKey}}","code":1,"flag":null,"name":null}
            """,
            bars:
            $$"""
            {"key":"{{firstKey}}","code":1,"flag":true,"name":"first"},
            {"key":"{{secondKey}}","code":1,"flag":true,"name":"second"}
            """);
        var previous = scenario.CreateCandidates(["code"], ["flag"]);
        var candidates = scenario.CreateCandidates(
            isCompositeKey ? ["key", "flag"] : ["key"],
            ["name"],
            previous);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        Assert.Equal("\"first\"", scenario.RenderFooName(0));
        Assert.Equal("\"first\"", scenario.RenderFooName(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_PreviousLookupSharedTargets(
        bool linked)
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"flag":false,"name":"bar-b"},
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"], enableLeafSharing: true);
        var candidates = scenario.CreateCandidates(
            ["key", "code"],
            ["name"],
            linked ? previous : null,
            enableLeafSharing: true);
        scenario.CreateVariableValueSets(previous, out _);
        var sharingGroupCount = scenario.CountSharingGroups();

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Equal(2, sharingGroupCount);
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":"bar-b"}
                """,
                """
                {"key":"a","code":1,"flag":null,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":null,"name":"bar-b"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchOneTargetPerPreviousProducer_When_HalfOfTargetsRepeatMatch()
    {
        // arrange
        // The plan analysis never links these lookups. The name of the second foo shows that its
        // own key is not matched again.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"a","code":null,"flag":false,"name":null},
            {"key":"b","code":null,"flag":true,"name":null},
            {"key":"b","code":null,"flag":true,"name":null}
            """,
            BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-true"}
                """,
                """
                {"key":"b","code":2,"flag":true,"name":"bar-b"}
                """,
                """
                {"key":"b","code":2,"flag":true,"name":"bar-b"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchEveryTarget_When_LessThanHalfOfTargetsRepeatMatch()
    {
        // arrange
        // The name of the second foo shows that its own key is matched.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"a","code":null,"flag":false,"name":null},
            {"key":"b","code":null,"flag":true,"name":null}
            """,
            BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(3, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-false"}
                """,
                """
                {"key":"b","code":2,"flag":true,"name":"bar-b"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchOneTargetPerPreviousProducer_When_AnotherLookupRan()
    {
        // arrange
        // The plan analysis never links these lookups. The name of the second foo shows that the
        // lookup of the bars in between does not discard what the previous lookup kept.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":null}
            """,
            bars:
            """
            {"key":"a","flag":true,"name":"is-true"},
            {"key":"a","flag":false,"name":"is-false"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["name"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.FillBars(["key"], ["code"]);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-true"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchEveryTarget_When_ObjectWasAddedAfterPreviousLookup()
    {
        // arrange
        using var scenario = Scenario.Create(FoosWithDifferentFlags, BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.AddOthers("""{"key":"c"}""");

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-false"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchEveryTarget_When_ObjectWasReplacedAfterPreviousLookup()
    {
        // arrange
        using var scenario = Scenario.Create(FoosWithDifferentFlags, BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.RemoveBar(2);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":1,"flag":false,"name":"is-false"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchEveryTarget_When_PreviousLookupRanInAnotherRequest()
    {
        // arrange
        using var scenario = Scenario.Create(FoosWithDifferentFlags, BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.Restart(FoosWithDifferentFlags, BarsWithDifferentFlags);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":null,"flag":true,"name":"is-true"}
                """,
                """
                {"key":"a","code":null,"flag":false,"name":"is-false"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepEveryTarget_When_ErrorWasAddedAfterPreviousLookup()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "code"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.AddError();

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Equal(0, reusedCount);
        remaining.MatchInlineSnapshots(
            [
                """
                {"__fusion_1_key":"a","__fusion_1_code":1}
                """
            ]);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":null,"name":null}
                """,
                """
                {"key":"a","code":1,"flag":null,"name":null}
                """
            ]);
    }

    [Theory]
    [InlineData("{ code }")]
    [InlineData("{ flag }")]
    public void CreateVariableValueSets_Should_MatchEveryTarget_When_FetchReplacedKeyValue(
        string selectionSet)
    {
        // arrange
        // The fetch returns another code for the second foo, also when it did not request it. The
        // flag of that foo is not set before, so the code is the only value that is replaced.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":1,"flag":true,"name":"first"},
            {"key":"a","code":2,"flag":true,"name":"second"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "code"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.AddFooResult(1, selectionSet, """{"data":{"flag":false,"code":2}}""");

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":null,"name":"first"}
                """,
                """
                {"key":"a","code":2,"flag":false,"name":"second"}
                """
            ]);
    }

    [Fact]
    public void CreateVariableValueSets_Should_MatchOtherTargets_When_TargetWasInvalidatedAfterPreviousLookup()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"a","code":null,"flag":false,"name":null},
            {"key":"a","code":null,"flag":true,"name":null}
            """,
            BarsWithDifferentFlags);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "flag"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.InvalidateFoo(2);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal("\"is-true\"", scenario.RenderFooName(0));
        Assert.Equal("\"is-false\"", scenario.RenderFooName(1));
        Assert.Equal("null", scenario.RenderFooName(2));
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_AnotherLookupRunsAfterPreviousLookup()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"b","code":null,"flag":true,"name":null},
            {"key":"a","code":null,"flag":true,"name":null},
            {"key":"b","code":null,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"name":"bar-b"},
            {"key":"a","code":1,"name":"bar-a"}
            """);
        var previous = scenario.CreateCandidates(["key"], ["code"]);
        var candidates = scenario.CreateCandidates(["key", "code"], ["name"], previous);
        scenario.CreateVariableValueSets(previous, out _);
        scenario.FillBars(["key"], ["flag"]);

        // act
        var remaining = scenario.CreateVariableValueSets(candidates, out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderEachFoo().MatchInlineSnapshots(
            [
                """
                {"key":"a","code":1,"flag":true,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":true,"name":"bar-b"}
                """,
                """
                {"key":"a","code":1,"flag":true,"name":"bar-a"}
                """,
                """
                {"key":"b","code":2,"flag":true,"name":"bar-b"}
                """
            ]);
    }

    [Fact]
    public void CreateRepresentationVariableValue_Should_FillEveryTarget_When_ProducersHoldSameCompositeKey()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"b","code":2,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"flag":true,"name":"b-2"},
            {"key":"a","code":1,"flag":true,"name":"a-1"}
            """);

        // act
        var representation = scenario.CreateRepresentation(["key", "code"], out var reusedCount);

        // assert
        Assert.True(representation.IsEmpty);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"a-1"},{"key":"b","code":2,"flag":true,"name":"b-2"},{"key":"a","code":1,"flag":false,"name":"a-1"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateRepresentationVariableValue_Should_SendUnmatchedEntity_When_OneTargetHasNoProducer()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"c","code":3,"flag":true,"name":null},
            {"key":"a","code":1,"flag":false,"name":null}
            """,
            bars:
            """
            {"key":"b","code":2,"flag":true,"name":"bar-b"},
            {"key":"a","code":1,"flag":true,"name":"bar-a"}
            """);

        // act
        var representation = scenario.CreateRepresentation(["key"], out var reusedCount);

        // assert
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            """
            {"representations":[{"__typename":"Foo","key":"c"}]}
            """,
            Encoding.UTF8.GetString(representation.Value.AsSequence().ToArray()));
        Assert.Equal(
            """
            [{"key":"a","code":1,"flag":true,"name":"bar-a"},{"key":"c","code":3,"flag":true,"name":null},{"key":"a","code":1,"flag":false,"name":"bar-a"}]
            """,
            scenario.RenderFoos());
    }

    [Fact]
    public void TryGetReusableFields_Should_ReturnFalse_When_ARequirementReadsAContextRoot()
    {
        // arrange
        var resultSelectionSet = ResultSelectionSet.Create(new SelectionSetNode([new FieldNode("name")]));
        var requirements = new[]
        {
            new OperationRequirement(
                "__fusion_1_id",
                new NamedTypeNode("ID"),
                SelectionPath.Root,
                new FieldSelectionMapParser("id").Parse(),
                []),
            new OperationRequirement(
                "__fusion_2_currency",
                new NamedTypeNode("String"),
                SelectionPath.Root,
                new FieldSelectionMapParser("$userContext.currency").Parse(),
                [new RequirementContextRoot("userContext", SelectionPath.Root.AppendField("users"), [])])
        };

        // act
        var reusable = EntityReuseCandidateMap.TryGetReusableFields(
            resultSelectionSet,
            requirements,
            forwardedVariableCount: 0,
            conditionCount: 0,
            out var responseNames,
            out var keyResponseNames);

        // assert
        Assert.False(reusable);
        Assert.Null(responseNames);
        Assert.Null(keyResponseNames);
    }

    [Fact]
    public void TryGetSimpleRequirementFieldName_Should_ReturnFalse_When_ThePathIsAContextPath()
    {
        // arrange
        var requirement = new OperationRequirement(
            "__fusion_1_currency",
            new NamedTypeNode("String"),
            SelectionPath.Root,
            new FieldSelectionMapParser("$userContext.currency").Parse(),
            [new RequirementContextRoot("userContext", SelectionPath.Root.AppendField("users"), [])]);

        // act
        var simple = FetchResultStore.TryGetSimpleRequirementFieldName(requirement, out var fieldName);

        // assert
        Assert.False(simple);
        Assert.Null(fieldName);
    }

    [Fact]
    public void CreateVariableValueSets_Should_ShareLeafEntitiesAndFormatIdentically_When_DuplicateLeafTargetsExist()
    {
        // arrange
        const string bars = """{"key":"1","code":10,"flag":true,"name":"Alpha"}""";
        const string foos =
            """{"key":"1","code":10,"flag":true},{"key":"1","code":10,"flag":true}"""
            + """,{"key":"1","code":99,"flag":false}""";
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(
            ["key"],
            out var reusedCount,
            enableLeafSharing: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderDocumentMinimized().MatchInlineSnapshot(
            """{"foos":[{"key":"1","code":10,"flag":true,"name":"Alpha"}"""
            + """,{"key":"1","code":10,"flag":true,"name":"Alpha"}"""
            + """,{"key":"1","code":99,"flag":false,"name":"Alpha"}]"""
            + ""","bars":[{"key":"1","code":10,"flag":true,"name":"Alpha"}],"others":null}""");
    }

    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(1, 3, true)]
    [InlineData(1, 20, false)]
    [InlineData(2, 2, false)]
    [InlineData(2, 3, true)]
    [InlineData(2, 20, false)]
    public void CreateVariableValueSets_Should_ShareTargetsOfSameProducer_When_TargetsRepeatKeys(
        int keyCount,
        int producerCount,
        bool isLastKeyLong)
    {
        // arrange
        var ids = Enumerable.Range(1, producerCount).ToArray();
        var bars = string.Join(",", ids.Select(i => RenderEntity(i, $"\"N{i}\"")));
        var foos = string.Join(",", ids.Concat(ids).Select(i => RenderEntity(i, "null")));
        using var scenario = Scenario.Create(foos, bars);
        string[] keyFields = keyCount == 1 ? ["key"] : ["key", "code"];

        // act
        var remaining = scenario.CreateVariableValueSets(
            keyFields,
            out var reusedCount,
            enableLeafSharing: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(producerCount, reusedCount);
        Assert.Equal(producerCount, scenario.CountSharingGroups());
        Assert.Equal(
            $$"""{"foos":[{{bars}},{{bars}}],"bars":[{{bars}}],"others":null}""",
            scenario.RenderDocumentMinimized());

        // A code that is no key is null, because only equal rows can be shared.
        string RenderEntity(int id, string name)
        {
            var key = isLastKeyLong && id == producerCount ? "key-longer-than-8-bytes" : $"k{id}";
            var code = keyCount == 1 ? "null" : id.ToString();
            return $$"""{"key":"{{key}}","code":{{code}},"flag":null,"name":{{name}}}""";
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(",\"name\":\"old\"", true)]
    public void CreateVariableValueSets_Should_ChangeValueVersion_When_ReusedValueReplacesSetValue(
        string nameOfSecondFoo,
        bool isReplaced)
    {
        // arrange
        // The first foo has no name, so only the second one can hold a value that is replaced.
        using var scenario = Scenario.Create(
            foos:
            $$"""
            {"key":"a","code":null,"flag":null},
            {"key":"a","code":null,"flag":null{{nameOfSecondFoo}}}
            """,
            bars: """{"key":"a","code":1,"flag":true,"name":"new"}""");
        var valueVersion = scenario.ValueVersion;

        // act
        scenario.CreateVariableValueSets(["key"], out _, enableLeafSharing: true);

        // assert
        Assert.Equal(1, scenario.CountSharingGroups());
        Assert.Equal("\"new\"", scenario.RenderFooName(1));
        Assert.Equal(isReplaced, scenario.ValueVersion != valueVersion);
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepSelectionOfTarget_When_ValueIsReused()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos: """{"key":"a","code":1,"flag":true,"name":null}""",
            bars: """{"key":"a","code":1,"flag":true,"name":"bar-a"}""");
        var selectionId = scenario.GetFirstFooSelectionId("name");

        // act
        scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Equal(1, reusedCount);
        Assert.Equal(selectionId, scenario.GetFirstFooSelectionId("name"));
    }

    [Fact]
    public void CreateVariableValueSets_Should_SpillSingleShortKeys_When_MoreThanSixteenProducersExist()
    {
        // arrange
        var bars = string.Join(",", Enumerable.Range(1, 20).Select(i => $$$"""{"key":"{{{i}}}","name":"N{{{i}}}"}"""));
        var foos = string.Join(",", Enumerable.Range(1, 20).Select(i => $$$"""{"key":"{{{i}}}"}"""));
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(20, reusedCount);
        Assert.Equal(
            "["
            + string.Join(
                ",",
                Enumerable.Range(1, 20).Select(
                    i => $$$"""{"key":"{{{i}}}","code":null,"flag":null,"name":"N{{{i}}}"}"""))
            + "]",
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_ReuseMultiKeyEntities_When_ShortCompositeKeysMatch()
    {
        // arrange
        const string bars =
            """{"key":"1","code":10,"flag":true,"name":"Alpha"},{"key":"2","code":20,"flag":false,"name":"Beta"}""";
        const string foos =
            """{"key":"1","code":10,"flag":true},{"key":"1","code":10,"flag":true}"""
            + """,{"key":"2","code":20,"flag":false}""";
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code", "flag"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderFoos().MatchInlineSnapshot(
            """[{"key":"1","code":10,"flag":true,"name":"Alpha"},{"key":"1","code":10,"flag":true,"name":"Alpha"}"""
            + """,{"key":"2","code":20,"flag":false,"name":"Beta"}]""");
    }

    [Fact]
    public void CreateVariableValueSets_Should_SpillMultiShortKeys_When_MoreThanSixteenProducersExist()
    {
        // arrange
        var bars = string.Join(
            ",",
            Enumerable.Range(1, 20).Select(i => $$$"""{"key":"{{{i}}}","code":{{{i * 10}}},"name":"N{{{i}}}"}"""));
        var foos = string.Join(
            ",",
            Enumerable.Range(1, 20).Select(i => $$$"""{"key":"{{{i}}}","code":{{{i * 10}}}}"""));
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(20, reusedCount);
        Assert.Equal(
            "["
            + string.Join(
                ",",
                Enumerable.Range(1, 20).Select(
                    i => $$$"""{"key":"{{{i}}}","code":{{{i * 10}}},"flag":null,"name":"N{{{i}}}"}"""))
            + "]",
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_SkipTargetWithoutKey_When_FirstKeyIsLongAndNonNullSecondKeyIsNull()
    {
        // arrange
        const string bars = """{"key":"1","code":10,"name":"Alpha"}""";
        const string foos = """{"key":"1","code":10},{"key":"very-long-identifier-exceeding-8-bytes","code":null}""";
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(["key", "code"], out var reusedCount, nonNullKeys: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        scenario.RenderFoos().MatchInlineSnapshot(
            """[{"key":"1","code":10,"flag":null,"name":"Alpha"}"""
            + """,{"key":"very-long-identifier-exceeding-8-bytes","code":null,"flag":null,"name":null}]""");
    }

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    public void CreateVariableValueSets_Should_FillAndShareEveryTarget_When_TargetsReachChunkBorder(
        int fooCount)
    {
        // arrange
        // A foo takes six rows and every further foo moves the first one by a row, so the end of
        // the first chunk of the result falls on each row of a foo in one of the cases.
        const string bars =
            """{"key":"a","code":1,"flag":true,"name":"bar-a"},{"key":"b","code":2,"flag":false,"name":"bar-b"}""";
        var indexes = Enumerable.Range(0, fooCount).ToArray();
        var foos = string.Join(",", indexes.Select(i => RenderFoo(i, "null")));
        var filledFoos = string.Join(",", indexes.Select(i => RenderFoo(i, $"\"bar-{GetKey(i)}\"")));
        using var scenario = Scenario.Create(foos, bars);

        // act
        var remaining = scenario.CreateVariableValueSets(
            ["key"],
            out var reusedCount,
            enableLeafSharing: true);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(2, scenario.CountSharingGroups());
        Assert.Equal(
            $$"""{"foos":[{{filledFoos}}],"bars":[{{bars}}],"others":null}""",
            scenario.RenderDocumentMinimized());

        static string GetKey(int index) => index % 2 == 0 ? "a" : "b";

        // A code and a flag are null, because only equal rows can be shared.
        static string RenderFoo(int index, string name)
            => $$"""{"key":"{{GetKey(index)}}","code":null,"flag":null,"name":{{name}}}""";
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void CreateVariableValueSets_Should_CompareEveryKeyByte_When_NumberKeyHasLength(int keyLength)
    {
        // arrange
        // The two keys differ in their last byte. A key of up to eight bytes is compared as one
        // number of that size.
        var first = new string('1', keyLength);
        var second = new string('1', keyLength - 1) + "2";
        using var scenario = Scenario.Create(
            foos:
            $$"""{"key":"x","code":{{second}},"flag":true,"name":null}"""
            + $$""",{"key":"y","code":{{first}},"flag":true,"name":null}"""
            + $$""",{"key":"z","code":{{second}},"flag":true,"name":null}""",
            bars:
            $$"""{"key":"p","code":{{first}},"flag":true,"name":"first"}"""
            + $$""",{"key":"q","code":{{second}},"flag":true,"name":"second"}""");

        // act
        var remaining = scenario.CreateVariableValueSets(["code"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(
            $$"""[{"key":"x","code":{{second}},"flag":true,"name":"second"}"""
            + $$""",{"key":"y","code":{{first}},"flag":true,"name":"first"}"""
            + $$""",{"key":"z","code":{{second}},"flag":true,"name":"second"}]""",
            scenario.RenderFoos());
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillTarget_When_KeyIsLastValueOfItsSource()
    {
        // arrange
        // The key of the second foo comes from a fetch whose answer ends right behind the key, so
        // the key cannot be read together with the bytes that follow it.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"b","code":1,"flag":true,"name":null},
            {"code":2,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"a","code":7,"flag":true,"name":"bar-a"},
            {"key":"b","code":8,"flag":true,"name":"bar-b"}
            """);
        scenario.AddFooResult(1, "{ key }", """{"data":{"key":"a"}}""");

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        scenario.RenderFoos().MatchInlineSnapshot(
            """
            [{"key":"b","code":1,"flag":true,"name":"bar-b"},{"key":"a","code":2,"flag":true,"name":"bar-a"}]
            """);
    }

    [Theory]
    [InlineData("\"|key-2\"")]
    [InlineData("\"key|-2\"")]
    [InlineData("\"key-2|\"")]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_KeyCrossesSourceChunkBorder(
        string borderKey)
    {
        // arrange
        // The keys of the first two foos start in the first chunk, all later ones lie in the
        // second chunk.
        using var scenario = Scenario.CreateWithChunkBorder(
            foos:
            $$"""
            {"key":"key-1","code":null,"flag":null,"name":null},
            {"key":{{borderKey}},"code":null,"flag":null,"name":null},
            {"key":"key-3","code":null,"flag":null,"name":null},
            {"key":"key-2","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"key-1","code":null,"flag":null,"name":"bar-1"},
            {"key":"key-2","code":null,"flag":null,"name":"bar-2"},
            {"key":"key-3","code":null,"flag":null,"name":"bar-3"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(
            ["key"],
            out var reusedCount,
            enableLeafSharing: true);

        // assert
        // Only targets that were matched on the raw bytes of their keys share their JSON.
        Assert.Empty(remaining);
        Assert.Equal(3, reusedCount);
        Assert.Equal(3, scenario.CountSharingGroups());
        scenario.RenderFoos().MatchInlineSnapshot(
            """[{"key":"key-1","code":null,"flag":null,"name":"bar-1"}"""
            + """,{"key":"key-2","code":null,"flag":null,"name":"bar-2"}"""
            + """,{"key":"key-3","code":null,"flag":null,"name":"bar-3"}"""
            + """,{"key":"key-2","code":null,"flag":null,"name":"bar-2"}]""");
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepTargetWithLongKey_When_ProducerKeysAreShort()
    {
        // arrange
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":1,"flag":true,"name":null},
            {"key":"key-longer-than-8-bytes","code":2,"flag":true,"name":null}
            """,
            bars:
            """
            {"key":"a","code":7,"flag":true,"name":"bar-a"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSets(["key"], out var reusedCount);

        // assert
        Assert.Equal(1, reusedCount);
        Assert.Single(remaining).MatchInlineSnapshot(
            """
            {"__fusion_1_key":"key-longer-than-8-bytes"}
            """);
        scenario.RenderFoos().MatchInlineSnapshot(
            """[{"key":"a","code":1,"flag":true,"name":"bar-a"}"""
            + """,{"key":"key-longer-than-8-bytes","code":2,"flag":true,"name":null}]""");
    }

    [Fact]
    public void CreateVariableValueSets_Should_FillEveryTarget_When_SelectionSetsOrderFieldsDifferently()
    {
        // arrange
        // The others select the fields of the foos in reverse order, so the key and the name have
        // another row offset in each selection set.
        using var scenario = Scenario.Create(
            foos:
            """
            {"key":"a","code":null,"flag":null,"name":null},
            {"key":"b","code":null,"flag":null,"name":null},
            {"key":"a","code":null,"flag":null,"name":null}
            """,
            bars:
            """
            {"key":"a","code":null,"flag":null,"name":"bar-a"},
            {"key":"b","code":null,"flag":null,"name":"bar-b"}
            """);
        scenario.AddOthers(
            """
            {"name":null,"flag":null,"code":null,"key":"b"},
            {"name":null,"flag":null,"code":null,"key":"a"},
            {"name":null,"flag":null,"code":null,"key":"b"}
            """);

        // act
        var remaining = scenario.CreateVariableValueSetsOfFoosAndOthers(
            ["key"],
            out var reusedCount);

        // assert
        // Only targets that were matched on the raw bytes of their keys share their JSON.
        Assert.Empty(remaining);
        Assert.Equal(2, reusedCount);
        Assert.Equal(2, scenario.CountSharingGroups());
        scenario.RenderDocumentMinimized().MatchInlineSnapshot(
            """{"foos":[{"key":"a","code":null,"flag":null,"name":"bar-a"}"""
            + """,{"key":"b","code":null,"flag":null,"name":"bar-b"}"""
            + """,{"key":"a","code":null,"flag":null,"name":"bar-a"}]"""
            + ""","bars":[{"key":"a","code":null,"flag":null,"name":"bar-a"}"""
            + """,{"key":"b","code":null,"flag":null,"name":"bar-b"}]"""
            + ""","others":[{"name":"bar-b","flag":null,"code":null,"key":"b"}"""
            + """,{"name":"bar-a","flag":null,"code":null,"key":"a"}"""
            + """,{"name":"bar-b","flag":null,"code":null,"key":"b"}]}""");
    }

    private sealed class Scenario : IDisposable
    {
        private readonly OperationPlan _plan = PlanOperation(s_schema, OperationText);
        private readonly FetchResultStore _store = new();
        private readonly List<MemoryArena> _arenas = [];

        public int ValueVersion => _store.Result.ValueVersion;

        public static Scenario Create(string foos, string bars)
        {
            var scenario = new Scenario();
            scenario.Initialize(foos, bars, Parse);
            return scenario;
        }

        /// <summary>
        /// Creates a scenario whose source lies in two chunks. The first chunk ends at the
        /// <c>|</c> in the JSON, which is not part of the source.
        /// </summary>
        public static Scenario CreateWithChunkBorder(string foos, string bars)
        {
            var scenario = new Scenario();
            scenario.Initialize(foos, bars, ParseTwoChunks);
            return scenario;
        }

        /// <summary>
        /// Cleans the store as the pool does and loads a new result into it.
        /// </summary>
        public void Restart(string foos, string bars)
        {
            _store.Clean(maxCollectTargetRetainLength: 256, maxDictionaryRetainCapacity: 256);
            Initialize(foos, bars, Parse);
        }

        /// <summary>
        /// Runs the lookup of the <c>foos</c> and returns the variables of the entities that
        /// still have to be fetched.
        /// </summary>
        public List<string> CreateVariableValueSets(
            string[] keyFields,
            out int reusedCount,
            bool nonNullKeys = false,
            bool enableLeafSharing = false)
            => CreateVariableValueSets(
                CreateCandidates(keyFields, ["name"], enableLeafSharing: enableLeafSharing),
                out reusedCount,
                nonNullKeys);

        /// <summary>
        /// Runs a lookup of the <c>foos</c> with the candidates and returns the variables of the
        /// entities that still have to be fetched.
        /// </summary>
        public List<string> CreateVariableValueSets(
            EntityReuseCandidateList candidates,
            out int reusedCount,
            bool nonNullKeys = false)
        {
            var remaining = _store.CreateVariableValueSets(
                [s_foos],
                [],
                CreateRequirements(candidates.KeyResponseNames.ToArray(), nonNullKeys),
                candidates,
                out reusedCount);

            return remaining
                .Select(t => Encoding.UTF8.GetString(t.Values.AsSequence().ToArray()))
                .ToList();
        }

        /// <summary>
        /// Runs a lookup of the <c>foos</c> and the <c>others</c> that takes the name of every
        /// entity from the <c>bars</c>, and returns the variables of the entities that still
        /// have to be fetched.
        /// </summary>
        public List<string> CreateVariableValueSetsOfFoosAndOthers(
            string[] keyFields,
            out int reusedCount)
        {
            var remaining = _store.CreateVariableValueSets(
                [s_foos, s_others],
                [],
                CreateRequirements(keyFields, nonNullKeys: false),
                CreateCandidates(keyFields, ["name"], enableLeafSharing: true),
                out reusedCount);

            return remaining
                .Select(t => Encoding.UTF8.GetString(t.Values.AsSequence().ToArray()))
                .ToList();
        }

        /// <summary>
        /// Runs a lookup of the <c>bars</c> that takes the fields of every bar from the
        /// <c>foos</c>.
        /// </summary>
        public void FillBars(string[] keyFields, string[] responseNames)
        {
            var remaining = _store.CreateVariableValueSets(
                [s_bars],
                [],
                CreateRequirements(keyFields, nonNullKeys: false),
                new EntityReuseCandidateList(
                    [s_foos],
                    responseNames,
                    keyFields,
                    CreateLayouts(keyFields, responseNames, enableLeafSharing: false)),
                out _);
            Assert.Empty(remaining);
        }

        /// <summary>
        /// Merges the payload of a fetch that requests the selection set into one of the
        /// <c>foos</c>.
        /// </summary>
        public void AddFooResult(int index, string selectionSet, string payload)
            => AddResult(GetFoo(index).CompactPath, selectionSet, payload);

        public void AddOthers(string others)
            => AddResult(
                CompactPath.Root,
                "{ others { name flag code key } }",
                $$$"""{"data":{"others":[{{{others}}}]}}""");

        public void InvalidateFoo(int index)
            => GetFoo(index).Invalidate();

        public void RemoveBar(int index)
            => _store.Result.Data.GetProperty("bars")[index].SetNullValue();

        public void AddError()
            => _store.AddError(ErrorHelper.NonNullViolation(Path.Root));

        /// <summary>
        /// Runs the entity lookup of the <c>foos</c> and returns the representations of the
        /// entities that still have to be fetched.
        /// </summary>
        public RepresentationValue CreateRepresentation(string[] keyFields, out int reusedCount)
        {
            var requirements = CreateRequirements(keyFields, nonNullKeys: false);
            var arguments = string.Join(", ", keyFields.Select(t => $"{t}: $__fusion_1_{t}"));
            var document = Utf8GraphQLParser.Parse($"{{ fooByKey({arguments}) {{ name }} }}");
            var lookupField = (FieldNode)document.Definitions
                .OfType<OperationDefinitionNode>()
                .Single()
                .SelectionSet
                .Selections[0];

            return _store.CreateRepresentationVariableValue(
                [s_foos],
                [],
                requirements,
                RepresentationShapeBuilder.Build(lookupField, requirements, s_schema, "Foo"),
                "Foo",
                "representations",
                CreateCandidates(keyFields, ["name"]),
                out reusedCount);
        }

        /// <summary>
        /// Creates the candidate list that the plan analysis creates for a lookup of the
        /// <c>foos</c> whose fields the <c>bars</c> hold.
        /// </summary>
        public EntityReuseCandidateList CreateCandidates(
            string[] keyFields,
            string[] responseNames,
            EntityReuseCandidateList? previousLookup = null,
            bool enableLeafSharing = false)
        {
            var candidates = new EntityReuseCandidateList(
                [s_bars],
                responseNames,
                keyFields,
                CreateLayouts(keyFields, responseNames, enableLeafSharing));

            if (previousLookup is not null)
            {
                candidates.LinkTo(previousLookup);
            }

            return candidates;
        }

        /// <summary>
        /// Counts the groups of <c>foos</c> that can share one formatted JSON. An element that
        /// shares with no other one is a group of its own.
        /// </summary>
        public int CountSharingGroups()
        {
            var document = _store.Result;
            var canonicalValues = new HashSet<int>();
            var unsharedCount = 0;

            foreach (var foo in document.Data.GetProperty("foos").EnumerateArray())
            {
                var reference = document._metaDb.Get(foo.Cursor);
                var start = document._metaDb.Get(
                    new CompositeResultDocument.Cursor(reference.Location));
                var startBytes = MemoryMarshal.AsBytes(
                    new ReadOnlySpan<CompositeResultDocument.DbRow>(in start));
                var locationOrRows = MemoryMarshal.Read<int>(
                    startBytes[CompositeResultDocument.DbRow.LocationOrRowsOffset..]);

                // The formatter ignores the canonical value of an object without the bit.
                if ((locationOrRows & CompositeResultDocument.DbRow.SharedFormattedBit) == 0)
                {
                    unsharedCount++;
                    continue;
                }

                canonicalValues.Add(
                    reference.SizeOrLength == 0 ? reference.Location : reference.SizeOrLength);
            }

            return unsharedCount + canonicalValues.Count;
        }

        public int GetFirstFooSelectionId(string responseName)
            => _store.Result.Data
                .GetProperty("foos")[0]
                .GetProperty(responseName)
                .AssertSelection()
                .Id;

        public string RenderDocumentMinimized()
        {
            using var buffer = new PooledArrayWriter();
            var writer = new HotChocolate.Text.Json.JsonWriter(buffer, default);
            _store.Result.WriteDataTo(writer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        public string RenderFoos()
            => Render(_store.Result.Data.GetProperty("foos"));

        public List<string> RenderEachFoo()
            => _store.Result.Data.GetProperty("foos").EnumerateArray().Select(Render).ToList();

        public string RenderFooName(int index)
            => Render(GetFoo(index).GetProperty("name"));

        public void Dispose()
        {
            _store.Dispose();

            foreach (var arena in _arenas)
            {
                arena.Dispose();
            }
        }

        private CompositeResultElement GetFoo(int index)
            => _store.Result.Data.GetProperty("foos")[index];

        private void AddResult(CompactPath path, string selectionSet, string payload)
        {
            var sourceArena = new MemoryArena();
            _arenas.Add(sourceArena);
            var document = Parse(sourceArena, payload);
            var added = _store.AddPartialResults(
                SelectionPath.Root,
                [new SourceSchemaResult(path, document)],
                ResultSelectionSet.Create(Utf8GraphQLParser.Syntax.ParseSelectionSet(selectionSet)),
                containsErrors: false);
            Assert.True(added);
        }

        private static string Render(CompositeResultElement element)
        {
            using var buffer = new PooledArrayWriter();
            element.WriteTo(buffer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        private static SourceResultDocument Parse(MemoryArena arena, string payload)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            return SourceResultDocument.Parse(arena, bytes, bytes.Length);
        }

        private static SourceResultDocument ParseTwoChunks(MemoryArena arena, string payload)
        {
            // White space in front of the payload moves the border to the end of the first chunk.
            // The gap behind that chunk holds none of the bytes that follow in the second one.
            const int gap = 8;
            var firstLength = SourceResultDocument.GetDataChunkSize(0);
            var secondLength = SourceResultDocument.GetDataChunkSize(1);
            var border = payload.IndexOf('|');
            var borderOffset = Encoding.UTF8.GetByteCount(payload.AsSpan(0, border));
            var padding = new string(' ', firstLength - borderOffset);
            var bytes = Encoding.UTF8.GetBytes(padding + payload.Remove(border, 1));
            var buffer = new byte[firstLength + gap + secondLength];
            var first = new MemorySegment(buffer, 0, firstLength);
            var second = new MemorySegment(buffer, firstLength + gap, secondLength);
            bytes.AsSpan(0, firstLength).CopyTo(first.Span);
            bytes.AsSpan(firstLength).CopyTo(second.Span);

            return SourceResultDocument.ParseFilled(
                arena,
                [first, second],
                usedChunks: 2,
                lastLength: bytes.Length - firstLength);
        }

        private void Initialize(
            string foos,
            string bars,
            Func<MemoryArena, string, SourceResultDocument> parse)
        {
            var resultArena = new MemoryArena();
            var sourceArena = new MemoryArena();
            _arenas.Add(resultArena);
            _arenas.Add(sourceArena);

            _store.Initialize(
                resultArena,
                s_schema,
                DefaultErrorHandler.Default,
                _plan.Operation,
                ErrorHandlingMode.Propagate,
                includeFlags: default,
                deferFlags: default,
                pathSegmentLocalPoolCapacity: 16);

            var node = Assert.IsType<OperationExecutionNode>(Assert.Single(_plan.RootNodes));
            var document = parse(
                sourceArena,
                $$$"""{"data":{"foos":[{{{foos}}}],"bars":[{{{bars}}}]}}""");
            var added = _store.AddPartialResults(
                SelectionPath.Root,
                [new SourceSchemaResult(CompactPath.Root, document)],
                node.ResultSelectionSet,
                containsErrors: false);
            Assert.True(added);
        }

        private static OperationRequirement[] CreateRequirements(string[] keyFields, bool nonNullKeys)
        {
            var requirements = new OperationRequirement[keyFields.Length];

            for (var i = 0; i < keyFields.Length; i++)
            {
                ITypeNode type = new NamedTypeNode(
                    keyFields[i] switch
                    {
                        "code" => "Int",
                        "flag" => "Boolean",
                        _ => "String"
                    });

                requirements[i] = new OperationRequirement(
                    $"__fusion_1_{keyFields[i]}",
                    nonNullKeys ? new NonNullTypeNode((NamedTypeNode)type) : type,
                    SelectionPath.Root,
                    new FieldSelectionMapParser(keyFields[i]).Parse(),
                    [],
                    null);
            }

            return requirements;
        }

        private EntityReuseLayout[] CreateLayouts(
            string[] keyFields,
            string[] responseNames,
            bool enableLeafSharing)
            => [
                CreateLayout("foos", keyFields, responseNames, enableLeafSharing),
                CreateLayout("bars", keyFields, responseNames, enableLeafSharing),
                CreateLayout("others", keyFields, responseNames, enableLeafSharing)
            ];

        private EntityReuseLayout CreateLayout(
            string rootField,
            string[] keyFields,
            string[] responseNames,
            bool enableLeafSharing)
        {
            var operation = _plan.Operation;
            Assert.True(operation.RootSelectionSet.TryGetSelection(rootField, out var rootSelection));
            var selectionSet = operation.GetSelectionSet(rootSelection);
            var keyRowOffsets = keyFields.Select(GetRowOffset).ToArray();
            var fieldRowOffsets = responseNames.Select(GetRowOffset).ToArray();
            int[] otherLeafRowOffsets;

            if (enableLeafSharing)
            {
                var offsets = new List<int>();

                foreach (var selection in selectionSet.Selections)
                {
                    var offset = CompositeResultDocument.GetValueRowOffset(selectionSet, selection);

                    if (!fieldRowOffsets.Contains(offset) && !keyRowOffsets.Contains(offset))
                    {
                        offsets.Add(offset);
                    }
                }

                otherLeafRowOffsets = [.. offsets];
            }
            else
            {
                otherLeafRowOffsets = [];
            }

            return new EntityReuseLayout(
                selectionSet.Id,
                keyRowOffsets,
                fieldRowOffsets,
                canShareTargets: enableLeafSharing,
                otherLeafRowOffsets: otherLeafRowOffsets);

            int GetRowOffset(string responseName)
            {
                Assert.True(selectionSet.TryGetSelection(responseName, out var selection));
                return CompositeResultDocument.GetValueRowOffset(selectionSet, selection);
            }
        }
    }
}
