using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution.Clients.AliasBatching;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Execution.Results;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Transport.Http;
using HotChocolate.Language;
using HotChocolate.Types;
using Microsoft.AspNetCore.HeaderPropagation;

namespace HotChocolate.Fusion.Execution.Clients;

public sealed class HttpSourceSchemaClientBufferedTests : SourceSchemaClientTestBase
{
    private const string JsonLines = "application/jsonl";
    private const string FieldAnswer = """{"data":{"field":"ok"}}""";
    private const string OkHead = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n";
    private const string LengthEnd = "Content-Length: 23\r\n\r\n" + FieldAnswer;
    private const string ChunkedHead = OkHead + "Transfer-Encoding: chunked\r\n\r\n";

    [Fact]
    public async Task ExecuteBufferedAsync_Should_MatchExecuteAsync_When_RequestHasOneVariableSet()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            "application/json",
            """{"data":{"field":"a"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 1);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(["""0 [0] {"field":"a"}"""]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_MatchExecuteAsync_When_VariableBatchResultsArriveOutOfOrder()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"variableIndex":2,"data":{"field":"c"}}""",
            """{"variableIndex":0,"data":{"field":"a"}}""",
            """{"variableIndex":1,"data":{"field":"b"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 3);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [2] {"field":"c"}""",
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_FanOutErrorResult_When_VariableIndexIsMissing()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"variableIndex":1,"data":{"field":"b"}}""",
            """{"errors":[{"message":"broken"}]}""",
            """{"variableIndex":2,"data":{"field":"c"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 3);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [1] {"field":"b"}""",
            "0 [0] errors",
            "0 [1] errors",
            "0 [2] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_FanOutErrorResult_When_OperationBatchReturnsTooManyResults()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"data":{"field":"a"}}""",
            """{"data":{"field":"b"}}""",
            """{"errors":[{"message":"unexpected"}]}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}""",
            "0 [0] errors",
            "0 [1] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_MatchExecuteAsync_When_OperationBatchResultsArriveOutOfOrder()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"requestIndex":2,"data":{"field":"c"}}""",
            """{"requestIndex":0,"data":{"field":"a"}}""",
            """{"requestIndex":1,"data":{"field":"b"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 3);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [2] {"field":"c"}""",
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_FanOutErrorResult_When_RequestIndexDisappears()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"requestIndex":1,"data":{"field":"b"}}""",
            """{"errors":[{"message":"broken"}]}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [1] {"field":"b"}""",
            "0 [0] errors",
            "0 [1] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteAsync_Should_MapResultsByRequestIndex_When_UploadSendsOperationBatch()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"requestIndex":1,"data":{"field":"b"}}""",
            """{"requestIndex":0,"data":{"field":"a"}}""");
        using var memory = new ChunkedArrayWriter();
        var context = fixture.CreateContext();
        context.RequestContext.Features.Set<IFileLookup>(new EmptyFileLookup());
        var request = CreateUploadRequest(fixture.RootNode, memory, variableCount: 2);

        // act
        var results = await ExecuteStreamedAsync(client, context, request);

        // assert
        results.MatchInlineSnapshots(
        [
            """0 [1] {"field":"b"}""",
            """0 [0] {"field":"a"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteAsync_Should_FanOutErrorResult_When_UploadBatchResultHasNoRequestIndex()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"errors":[{"message":"broken"}]}""");
        using var memory = new ChunkedArrayWriter();
        var context = fixture.CreateContext();
        context.RequestContext.Features.Set<IFileLookup>(new EmptyFileLookup());
        var request = CreateUploadRequest(fixture.RootNode, memory, variableCount: 2);

        // act
        var results = await ExecuteStreamedAsync(client, context, request);

        // assert
        results.MatchInlineSnapshots(
        [
            "0 [0] errors",
            "0 [1] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_DeliverReadResultsThenThrow_When_ResponseFailsMidStream()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            static () => new FailingStream(
                CreateJsonLines(
                    """{"variableIndex":0,"data":{"field":"a"}}""",
                    """{"variableIndex":1,"data":{"field":"b"}}""")),
            JsonLines);
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 3);

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}""",
            "IOException: The connection was reset."
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_StopReadingAndDisposeResponse_When_SinkDeclinesResult()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var stream = new TrackingStream(
            CreateJsonLines(
                """{"variableIndex":0,"data":{"field":"a"}}""",
                """{"variableIndex":1,"data":{"field":"b"}}"""));
        await using var client = CreateClient(SourceSchemaClientCapabilities.Default, () => stream, JsonLines);
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2);
        var sink = new RecordingSink(stopAfter: 1);

        // act
        await client.ExecuteBufferedAsync(context, request, sink, TestContext.Current.CancellationToken);

        // assert
        new { ReceivedResults = sink.Format(), StreamDisposed = stream.IsDisposed }.MatchInlineSnapshot(
            """
            {
              "ReceivedResults": [
                "0 [0] {\"field\":\"a\"}"
              ],
              "StreamDisposed": true
            }
            """);
        sink.DisposeResults();
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MatchExecuteBatchAsync_When_ResultsCarryRequestIndex()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"requestIndex":1,"data":{"field":"b"}}""",
            """{"requestIndex":0,"data":{"field":"a"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 0),
            CreateRequest(fixture.RootNode, variableCount: 0));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """1 root {"field":"b"}""",
            """0 root {"field":"a"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MatchExecuteBatchAsync_When_BatchHasOneRequest()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"variableIndex":1,"data":{"field":"b"}}""",
            """{"variableIndex":0,"data":{"field":"a"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(CreateRequest(fixture.RootNode, variableCount: 2));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [1] {"field":"b"}""",
            """0 [0] {"field":"a"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MapResultToEveryRequest_When_RequestIndexIsMissing()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"errors":[{"message":"broken"}]}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 0),
            CreateRequest(fixture.RootNode, variableCount: 2));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            "0 root errors",
            "1 [0] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MapResultToEveryVariableSet_When_VariableIndexIsMissing()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"requestIndex":1,"data":{"field":"b"}}""",
            """{"requestIndex":0,"errors":[{"message":"broken"}]}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2),
            CreateRequest(fixture.RootNode, variableCount: 0));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """1 root {"field":"b"}""",
            "0 [0] errors",
            "0 [1] errors"
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MapFlattenedRequestIndex_When_VariableBatchingIsNotSupported()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"requestIndex":2,"data":{"field":"c"}}""",
            """{"requestIndex":0,"data":{"field":"a"}}""",
            """{"requestIndex":1,"data":{"field":"b"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2),
            CreateRequest(fixture.RootNode, variableCount: 1));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """1 [0] {"field":"c"}""",
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MapResultsInOrder_When_FlattenedResultsCarryNoRequestIndex()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"data":{"field":"a"}}""",
            """{"data":{"field":"b"}}""",
            """{"data":{"field":"c"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2),
            CreateRequest(fixture.RootNode, variableCount: 0));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}""",
            """1 root {"field":"c"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_DeliverPriorResultsThenThrow_When_RequestIndexIsOutOfRange()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"requestIndex":0,"data":{"field":"a"}}""",
            """{"requestIndex":5,"data":{"field":"b"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 0),
            CreateRequest(fixture.RootNode, variableCount: 0));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 root {"field":"a"}""",
            "InvalidOperationException: The batch response contains an invalid requestIndex '5'."
        ]);
    }

    [Fact]
    public async Task ExecuteBatchAsync_Should_MapRequestIndexToVariableSet_When_UploadBatchIsFlattened()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            JsonLines,
            """{"requestIndex":2,"data":{"field":"c"}}""",
            """{"requestIndex":0,"data":{"field":"a"}}""",
            """{"requestIndex":1,"data":{"field":"b"}}""");
        using var memory = new ChunkedArrayWriter();
        var context = fixture.CreateContext();
        context.RequestContext.Features.Set<IFileLookup>(new EmptyFileLookup());
        var requests = ImmutableArray.Create(
            CreateUploadRequest(fixture.RootNode, memory, variableCount: 2),
            CreateUploadRequest(fixture.RootNode, memory, variableCount: 1));

        // act
        var results = await ExecuteBatchStreamedAsync(client, context, requests);

        // assert
        results.MatchInlineSnapshots(
        [
            """1 [0] {"field":"c"}""",
            """0 [0] {"field":"a"}""",
            """0 [1] {"field":"b"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_ReportRequestIndex_When_FlattenedIndexIsOutOfRange()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.RequestBatching,
            JsonLines,
            """{"requestIndex":0,"data":{"field":"a"}}""",
            """{"requestIndex":3,"data":{"field":"b"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2),
            CreateRequest(fixture.RootNode, variableCount: 1));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            """0 [0] {"field":"a"}""",
            "InvalidOperationException: The batch response contains an invalid requestIndex '3'."
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_MatchExecuteAsync_When_VariableSetsAreAliasBatched()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_1_field":"b","_0_field":"a"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            "0 [0] \"a\"",
            "0 [1] \"b\""
        ]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ExecuteBufferedAsync_Should_HandOnEveryResultOnce_When_SinkTakesNoAliasBatch(
        bool acceptsAliasBatches,
        int expectedOfferCount)
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_1_field":"b","_0_field":"a","_2_field":"c"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 3, lookupTypeName: "Query");
        var sink = new RecordingSink(acceptsAliasBatches: acceptsAliasBatches);

        // act
        await client.ExecuteBufferedAsync(
            context,
            request,
            sink,
            TestContext.Current.CancellationToken);

        // assert
        sink.FormatAndDispose().MatchInlineSnapshots(
        [
            "0 [0] \"a\"",
            "0 [1] \"b\"",
            "0 [2] \"c\""
        ]);
        Assert.Equal(expectedOfferCount, sink.AliasBatchOfferCount);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_StopReadingAndDisposeResponse_When_SinkDeclinesAliasBatchedResult()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var stream = new TrackingStream(Encoding.UTF8.GetBytes("""{"data":{"_0_field":"a","_1_field":"b"}}"""));
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            () => stream,
            "application/json");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");
        var sink = new RecordingSink(stopAfter: 1);

        // act
        await client.ExecuteBufferedAsync(context, request, sink, TestContext.Current.CancellationToken);

        // assert
        new { ReceivedResults = sink.Format(), StreamDisposed = stream.IsDisposed }.MatchInlineSnapshot(
            """
            {
              "ReceivedResults": [
                "0 [0] \"a\""
              ],
              "StreamDisposed": true
            }
            """);
        sink.DisposeResults();
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_FailRequest_When_AliasBatchedResponseNamesUnknownItem()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_0_field":"a","_2_field":"c"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");

        // act
        var streamed = await ExecuteStreamedAsync(client, context, request);
        var buffered = await ExecuteBufferedAsync(client, context, request);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            "InvalidOperationException: The batched response does not follow the shape of the batched "
                + "request that was sent to the source schema 'A'."
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_MatchExecuteBatchAsync_When_OperationsAreAliasBatched()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_0_field":"a","_1_field":"b","_2_field":"c"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query"),
            CreateRequest(fixture.RootNode, variableCount: 1, lookupTypeName: "Query"));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            "0 [0] \"a\"",
            "0 [1] \"b\"",
            "1 [0] \"c\""
        ]);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_ReleaseResponseDocument_When_ResultCallbackThrows()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var seen = new List<SourceSchemaResult>();
        var response = """{"data":{"_0_field":"a","_1_field":"b","_2_field":"c"}}"""u8.ToArray();
        var graphQLClient = new DefaultGraphQLHttpClient(
            new HttpClient(new StaticResponseHandler(() => new MemoryStream(response), "application/json")),
            disposeInnerClient: true);
        await using var client = new HttpSourceSchemaClient(
            graphQLClient,
            new HttpSourceSchemaClientConfiguration(
                "A",
                new Uri("http://localhost:5000/graphql"),
                capabilities: SourceSchemaClientCapabilities.AliasBatching,
                onSourceSchemaResult: (_, _, result) =>
                {
                    seen.Add(result);

                    if (seen.Count == 2)
                    {
                        throw new InvalidOperationException("The callback failed.");
                    }
                }));
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query"),
            CreateRequest(fixture.RootNode, variableCount: 1, lookupTypeName: "Query"));

        // act
        var received = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        // The document is released once the result of the failed callback is freed as well.
        received.MatchInlineSnapshots(
        [
            "0 [0] \"a\"",
            "InvalidOperationException: The callback failed."
        ]);
        Assert.IsType<ObjectDisposedException>(Record.Exception(() => seen[1].Data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_Should_CreatePathBeforeCallback_When_TargetIsCursor(bool buffered)
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var seen = new List<(bool IsCreated, string Path)>();
        await using var client = CreatePathRecordingClient(
            SourceSchemaClientCapabilities.Default,
            "application/json",
            """{"data":{"field":"a"}}""",
            seen);
        var context = fixture.CreateContext();
        var request = CreateCursorRequest(fixture.RootNode, context);
        var path = FormatPath(context, request.Variables[0].Path);

        // act
        _ = buffered
            ? await ExecuteBufferedAsync(client, context, request)
            : await ExecuteStreamedAsync(client, context, request);

        // assert
        Assert.Equal("field", path);
        Assert.Equal(new[] { (true, path) }, seen);
    }

    [Theory]
    [InlineData(SourceSchemaClientCapabilities.RequestBatching, false)]
    [InlineData(SourceSchemaClientCapabilities.RequestBatching, true)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, false)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, true)]
    public async Task ExecuteBatchAsync_Should_CreatePathBeforeCallback_When_TargetsAreCursors(
        SourceSchemaClientCapabilities capabilities,
        bool buffered)
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var usesAliases = capabilities is SourceSchemaClientCapabilities.AliasBatching;
        var seen = new List<(bool IsCreated, string Path)>();
        await using var client = CreatePathRecordingClient(
            capabilities,
            usesAliases ? "application/json" : JsonLines,
            usesAliases
                ? """{"data":{"_0_field":"a","_1_field":"b"}}"""
                : """
                  {"requestIndex":0,"data":{"field":"a"}}
                  {"requestIndex":1,"data":{"field":"b"}}

                  """,
            seen);
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateCursorRequest(fixture.RootNode, context),
            CreateCursorRequest(fixture.RootNode, context));
        var path = FormatPath(context, requests[0].Variables[0].Path);

        // act
        _ = buffered
            ? await ExecuteBatchBufferedAsync(client, context, requests)
            : await ExecuteBatchStreamedAsync(client, context, requests);

        // assert
        Assert.Equal("field", path);
        Assert.Equal(new[] { (true, path), (true, path) }, seen);
    }

    [Fact]
    public async Task ExecuteBatchBufferedAsync_Should_SendRequestOnItsOwn_When_RequestCannotJoinAliasBatch()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateSequenceClient(
            SourceSchemaClientCapabilities.AliasBatching,
            """{"data":{"_0_field":"a","_1_field":"b"}}""",
            """{"data":{"field":"c"}}""");
        var context = fixture.CreateContext();
        var requests = ImmutableArray.Create(
            CreateRequest(fixture.RootNode, variableCount: 1, lookupTypeName: "Query"),
            CreateRequest(fixture.RootNode, variableCount: 0),
            CreateRequest(fixture.RootNode, variableCount: 1, lookupTypeName: "Query"));

        // act
        var streamed = await ExecuteBatchStreamedAsync(client, context, requests);
        var buffered = await ExecuteBatchBufferedAsync(client, context, requests);

        // assert
        Assert.Equal(streamed, buffered);
        buffered.MatchInlineSnapshots(
        [
            "0 [0] \"a\"",
            "2 [0] \"b\"",
            """1 root {"field":"c"}"""
        ]);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_TrackTransport_When_TelemetryIsCollected()
    {
        // arrange
        await using var fixture =
            await SourceSchemaClientTestFixture.CreateAsync(collectTelemetry: true);
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            "application/json",
            """{"data":{"field":"a"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 1);

        // act
        var results = await ExecuteBufferedAsync(client, context, request);

        // assert
        var (uri, contentType) = context.GetTransportDetails(fixture.RootNode);
        results.MatchInlineSnapshots(["""0 [0] {"field":"a"}"""]);
        Assert.Equal("http://localhost:5000/graphql", uri?.ToString());
        Assert.Equal("application/json; charset=utf-8", contentType);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_TrackTransport_When_VariableSetsAreAliasBatched()
    {
        // arrange
        await using var fixture =
            await SourceSchemaClientTestFixture.CreateAsync(collectTelemetry: true);
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_0_field":"a","_1_field":"b"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");

        // act
        var results = await ExecuteBufferedAsync(client, context, request);

        // assert
        var (uri, contentType) = context.GetTransportDetails(fixture.RootNode);
        results.MatchInlineSnapshots(["0 [0] \"a\"", "0 [1] \"b\""]);
        Assert.Equal("http://localhost:5000/graphql", uri?.ToString());
        Assert.Equal("application/json; charset=utf-8", contentType);
    }

    [Fact]
    public async Task ExecuteAsync_Should_TrackTransport_When_VariableSetsAreAliasBatched()
    {
        // arrange
        await using var fixture =
            await SourceSchemaClientTestFixture.CreateAsync(collectTelemetry: true);
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_0_field":"a","_1_field":"b"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");

        // act
        var results = await ExecuteStreamedAsync(client, context, request);

        // assert
        var (uri, contentType) = context.GetTransportDetails(fixture.RootNode);
        results.MatchInlineSnapshots(["0 [0] \"a\"", "0 [1] \"b\""]);
        Assert.Equal("http://localhost:5000/graphql", uri?.ToString());
        Assert.Equal("application/json; charset=utf-8", contentType);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_InvokeReceivedHook_When_CustomClientSetsHookWhileSending()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        var graphQLClient = new LateHookGraphQLHttpClient("""{"data":{"field":"a"}}""");
        await using var client = new HttpSourceSchemaClient(
            graphQLClient,
            new HttpSourceSchemaClientConfiguration(
                "A",
                new Uri("http://localhost:5000/graphql")));
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 1);

        // act
        var results = await ExecuteBufferedAsync(client, context, request);

        // assert
        results.MatchInlineSnapshots(["""0 [0] {"field":"a"}"""]);
        Assert.Equal(System.Net.HttpStatusCode.OK, graphQLClient.ReceivedStatusCode);
    }

    [Fact]
    public async Task CanExecuteBuffered_Should_ReturnFalse_When_RequestNeedsIteratorPath()
    {
        // arrange
        // act
        var result = new
        {
            Query = HttpSourceSchemaClient.CanExecuteBuffered(OperationType.Query, requiresFileUpload: false),
            Subscription = HttpSourceSchemaClient.CanExecuteBuffered(
                OperationType.Subscription,
                requiresFileUpload: false),
            FileUpload = HttpSourceSchemaClient.CanExecuteBuffered(OperationType.Query, requiresFileUpload: true)
        };

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "Query": true,
              "Subscription": false,
              "FileUpload": false
            }
            """);
    }

    [Fact]
    public async Task CanExecuteBatchBuffered_Should_ReturnFalse_When_BatchNeedsIteratorPath()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var defaultClient = CreateClient(SourceSchemaClientCapabilities.Default, "application/json");
        await using var singleRequestClient = CreateClient(SourceSchemaClientCapabilities.None, "application/json");
        await using var aliasClient = CreateClient(SourceSchemaClientCapabilities.AliasBatching, "application/json");
        var query = CreateRequest(fixture.RootNode, variableCount: 0);

        // act
        var result = new
        {
            Query = defaultClient.CanExecuteBatchBuffered([query, query]),
            Subscription = defaultClient.CanExecuteBatchBuffered(
                [query, query with { OperationType = OperationType.Subscription }]),
            FileUpload = defaultClient.CanExecuteBatchBuffered(
                [query with { RequiresFileUpload = true }, query with { RequiresFileUpload = true }]),
            SingleRequests = singleRequestClient.CanExecuteBatchBuffered([query, query]),
            AliasBatchedOperations = aliasClient.CanExecuteBatchBuffered([query, query]),
            AliasBatchedSubscription = aliasClient.CanExecuteBatchBuffered(
                [query, query with { OperationType = OperationType.Subscription }])
        };

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "Query": true,
              "Subscription": false,
              "FileUpload": false,
              "SingleRequests": false,
              "AliasBatchedOperations": true,
              "AliasBatchedSubscription": false
            }
            """);
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_UseDirectDocumentPath_When_NoErrorsAndNoCallback()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            "application/json",
            """{"data":{"field":"ok"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 0);
        var collector = new SourceSchemaResultCollector(initialCapacity: 1);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.NotNull(collector.SingleDocument);
            Assert.Null(collector.Single);
            Assert.Null(collector.AliasBatchItems);
            Assert.Equal(1, collector.Count);
            Assert.False(collector.HasErrors);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_UseDirectAliasBatchPath_When_AliasBatchedAndNoErrors()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.AliasBatching,
            "application/json",
            """{"data":{"_0_field":"a","_1_field":"b"}}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");
        var collector = new SourceSchemaResultCollector(initialCapacity: 2);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.NotNull(collector.SingleDocument);
            Assert.NotNull(collector.AliasBatchItems);
            Assert.Null(collector.Single);
            Assert.Equal(2, collector.Count);
            Assert.False(collector.HasErrors);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_FallbackToSourceSchemaResult_When_ResponseHasErrors()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var client = CreateClient(
            SourceSchemaClientCapabilities.Default,
            "application/json",
            """{"data":{"field":null},"errors":[{"message":"boom"}]}""");
        var context = fixture.CreateContext();
        var request = CreateRequest(fixture.RootNode, variableCount: 0);
        var collector = new SourceSchemaResultCollector(initialCapacity: 1);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.Null(collector.SingleDocument);
            Assert.NotNull(collector.Single);
            Assert.Equal(1, collector.Count);
            Assert.True(collector.HasErrors);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_HandOnDocument_When_DirectTransportReadsNoErrors()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(
                stream,
                """{"data":{"field":"ok"}}"""));
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            pool);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount: 0);
        var collector = new SourceSchemaResultCollector(initialCapacity: 1);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.Equal(
                """{"data":{"field":"ok"}}""",
                collector.SingleDocument?.Root.GetRawText());
            Assert.Null(collector.Single);
            Assert.Equal(1, collector.Count);
            Assert.Single(server.CapturedRequests);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_HandOnMergeItems_When_DirectTransportReadsNoErrors()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(
                stream,
                """{"data":{"_0_field":"a","_1_field":"b"}}"""));
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.AliasBatching,
            server.Uri,
            handler,
            pool);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount: 2, lookupTypeName: "Query");
        var collector = new SourceSchemaResultCollector(initialCapacity: 2);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.NotNull(collector.AliasBatchItems);
            Assert.Null(collector.Single);
            Assert.Equal(2, collector.Count);
            Assert.False(collector.HasErrors);
            Assert.Single(server.CapturedRequests);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_HandOnResult_When_DirectTransportReadsErrors()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(
                stream,
                """{"data":{"field":null},"errors":[{"message":"boom"}]}"""));
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            pool);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount: 0);
        var collector = new SourceSchemaResultCollector(initialCapacity: 1);

        try
        {
            // act
            await client.ExecuteBufferedAsync(
                context,
                request,
                collector,
                TestContext.Current.CancellationToken);

            // assert
            Assert.Null(collector.SingleDocument);
            Assert.NotNull(collector.Single);
            Assert.True(collector.HasErrors);
            Assert.Single(server.CapturedRequests);
        }
        finally
        {
            collector.DisposeResults();
        }
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_SendMutationOnce_When_SourceRedirects()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer((stream, received) =>
        {
            if (received.StartsWith("GET ", StringComparison.Ordinal))
            {
                return LoopbackHttpServer.WriteJsonResponse(stream, """{"data":{"field":"ok"}}""");
            }

            stream.Write(
                "HTTP/1.1 303 See Other\r\nLocation: /result\r\nContent-Length: 0\r\n\r\n"u8);
            return true;
        });
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            pool,
            fallbackHandler: handler);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(
            fixture.RootNode,
            variableCount: 0,
            operationType: OperationType.Mutation);

        // act
        var results = await ExecuteBufferedAsync(client, context, request);

        // assert
        results.MatchInlineSnapshots(["""0 root {"field":"ok"}"""]);
        Assert.Equal(
            ["POST /graphql HTTP/1.1", "GET /result HTTP/1.1"],
            server.CapturedRequests.Select(static received => received.Split("\r\n")[0]));
    }

    [Fact]
    public async Task ExecuteBufferedAsync_Should_SendMutationThroughHttpClient_When_RedirectsAreNotFollowed()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, FieldAnswer));
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            pool,
            fallbackHandler: handler);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(
            fixture.RootNode,
            variableCount: 0,
            operationType: OperationType.Mutation);

        // act
        var results = await ExecuteBufferedAsync(client, context, request);

        // assert
        results.MatchInlineSnapshots(["""0 root {"field":"ok"}"""]);
        Assert.Equal(["HttpClient"], server.GetSenders());
    }

    [Theory]
    [InlineData("HTTP/1.0 200 OK\r\nContent-Type: application/json\r\n" + LengthEnd)]
    [InlineData("HTTP/1.2 200 OK\r\nContent-Type: application/json\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 2x0 OK\r\nContent-Type: application/json\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 2000 OK\r\nContent-Type: application/json\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 100 Continue\r\n\r\n" + OkHead + LengthEnd)]
    [InlineData("HTTP/1.1 103 Early Hints\r\nX: a\r\n\r\n" + OkHead + LengthEnd)]
    [InlineData("HTTP/1.1 204 No Content\r\nContent-Type: application/json\r\n\r\n")]
    [InlineData("HTTP/1.1 302 Found\r\nLocation: /result\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 302 Found\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 304 Not Modified\r\n\r\n")]
    [InlineData(
        "HTTP/1.1 200 OK\nContent-Type: application/json\nContent-Length: 23\n\n" + FieldAnswer)]
    [InlineData(
        "HTTP/1.1 200 OK\nContent-Type: application/json\nTransfer-Encoding: chunked\n\n"
        + "17\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\nContent-Type: application/json\n\n" + FieldAnswer)]
    [InlineData(OkHead + "X: a\n" + LengthEnd)]
    [InlineData(OkHead + "X: a\rb\r\n" + LengthEnd)]
    [InlineData(OkHead + "X: a\0b\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type:\r\n application/json\r\n" + LengthEnd)]
    [InlineData(OkHead + "Connection: keep-alive,\r\n close\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type : application/json\r\n" + LengthEnd)]
    [InlineData(OkHead + ": a\r\n" + LengthEnd)]
    [InlineData(OkHead + "a line without a colon\r\n" + LengthEnd)]
    [InlineData(OkHead + "X(a): b\r\n" + LengthEnd)]
    [InlineData(OkHead + "Content-Type: text/html\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\n" + LengthEnd)]
    [InlineData("HTTP/1.1 200 OK\r\n" + LengthEnd)]
    [InlineData(
        "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=iso-8859-1\r\n" + LengthEnd)]
    [InlineData(
        "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8; profile=example\r\n"
        + LengthEnd)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type: application/json;\r\n" + LengthEnd)]
    [InlineData(
        "HTTP/1.1 500 Internal Server Error\r\n"
        + "Content-Type: application/graphql-response+json; charset=iso-8859-1\r\n" + LengthEnd)]
    [InlineData(
        "HTTP/1.1 503 Service Unavailable\r\n"
        + "Content-Type: text/html; profile=\"application/graphql-response+json\"\r\n" + LengthEnd)]
    [InlineData(
        "HTTP/1.1 500 Internal Server Error\r\n"
        + "Content-Type: application/json\r\nContent-Type: text/html\r\n" + LengthEnd)]
    [InlineData(OkHead + "Transfer-Encoding: gzip, chunked\r\n\r\n17\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(
        OkHead + "Content-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n"
        + "17\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(OkHead + "Content-Length: 23\r\n" + LengthEnd)]
    [InlineData(OkHead + "Content-Length: +23\r\n\r\n" + FieldAnswer)]
    [InlineData(OkHead + "Content-Length: 9223372036854775808\r\n\r\n" + FieldAnswer)]
    [InlineData(OkHead + "Content-Length: 00000000000000000000\r\n\r\n" + FieldAnswer)]
    [InlineData(OkHead + "\r\n" + FieldAnswer)]
    [InlineData(ChunkedHead + "17;a=b\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "17 \r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "17\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "17\r" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "00000000000000017\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "x\r\n" + FieldAnswer + "\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "8\r\n{\"data\":\nF\r\n{\"field\":\"ok\"}}\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "8\r\n{\"data\":\rF\r\n{\"field\":\"ok\"}}\r\n0\r\n\r\n")]
    [InlineData(ChunkedHead + "8\r\n{\"data\":\r\n0\r\nX: a\r\n\r\n")]
    public async Task ExecuteBufferedAsync_Should_GiveResultOfHttpClient_When_AnswerIsNotPlain(
        string response)
        => await AssertResultOfHttpClientAsync(response);

    [Fact]
    public async Task ExecuteBufferedAsync_Should_GiveResultOfHttpClient_When_HeadHasMoreThan8KB()
        => await AssertResultOfHttpClientAsync(
            $"{OkHead}X: {new string('h', 9 * 1024)}\r\n{LengthEnd}");

    [Fact]
    public async Task ExecuteBufferedAsync_Should_SendCookieNext_When_SourceHasSetIt()
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer((stream, request) =>
        {
            var answer = request.Contains("Cookie: a=b", StringComparison.Ordinal)
                ? """{"data":{"field":"b"}}"""
                : """{"data":{"field":"a"}}""";
            stream.Write(
                Encoding.ASCII.GetBytes(
                    $"{OkHead}Set-Cookie: a=b\r\nContent-Length: 22\r\n\r\n{answer}"));
            return true;
        });
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            pool,
            fallbackHandler: handler);

        // act
        var first = await ExecuteQueryAsync(client, fixture);
        var second = await ExecuteQueryAsync(client, fixture);

        // assert
        first.MatchInlineSnapshots(["""0 root {"field":"a"}"""]);
        second.MatchInlineSnapshots(["""0 root {"field":"b"}"""]);
        Assert.Equal(
            ["direct", "HttpClient", "HttpClient, Cookie: a=b"],
            server.GetSenders());
        Assert.Equal(1, handler.CookieContainer.Count);
    }

    [Theory]
    [InlineData(SourceSchemaClientCapabilities.Default, 0)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, 2)]
    public async Task ExecuteBufferedAsync_Should_ThrowTaskCanceled_When_CallerCancels(
        SourceSchemaClientCapabilities capabilities,
        int variableCount)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer((_, _) => received.TrySetResult());
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var client = CreateDirectClient(capabilities, server.Uri, handler, pool);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount, lookupTypeName: "Query");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // act
        var call = client
            .ExecuteBufferedAsync(context, request, new RecordingSink(), cts.Token)
            .AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await cts.CancelAsync();
        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() => call);

        // assert
        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.Equal(["direct"], server.GetSenders());
    }

    [Theory]
    [InlineData(SourceSchemaClientCapabilities.Default, 0)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, 2)]
    public async Task ExecuteBufferedAsync_Should_ThrowSameException_When_CallerHasNotCanceled(
        SourceSchemaClientCapabilities capabilities,
        int variableCount)
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues();
        using var handler = new HeaderPropagationMessageHandler(
            new HeaderPropagationMessageHandlerOptions { Headers = { "X-A" } },
            propagation)
        {
            InnerHandler = sockets
        };
        var uri = new Uri("http://127.0.0.1:5000/graphql");
        var pool = new DirectHttp11Pool(CreatePoolKey(uri, sockets));
        await using var client = CreateDirectClient(capabilities, uri, handler, pool);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount, lookupTypeName: "Query");
        var expected = new OperationCanceledException(new CancellationToken(canceled: true));
        propagation.Headers = new CallbackDictionary(() => throw expected) { ["X-A"] = "a" };

        // act
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await client.ExecuteBufferedAsync(
                context,
                request,
                new RecordingSink(),
                TestContext.Current.CancellationToken));

        // assert
        Assert.Same(expected, exception);
    }

    [Theory]
    [InlineData(SourceSchemaClientCapabilities.Default, 0)]
    [InlineData(SourceSchemaClientCapabilities.AliasBatching, 2)]
    public async Task ExecuteBufferedAsync_Should_DisposeDocument_When_AnswerIsNotAnObject(
        SourceSchemaClientCapabilities capabilities,
        int variableCount)
    {
        // arrange
        const string answer = "[]";
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, answer));
        using var handler = new SocketsHttpHandler();
        var pool = new DirectHttp11Pool(CreatePoolKey(server.Uri, handler));
        await using var directClient = CreateDirectClient(capabilities, server.Uri, handler, pool);
        await using var httpClient = CreateClient(capabilities, "application/json", answer);
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        var request = CreateRequest(fixture.RootNode, variableCount, lookupTypeName: "Query");
        using var listener = new DisposedDocumentListener();

        // act
        var directError = await ExecuteFailingAsync(directClient, context, request);
        var directCount = listener.Count;
        var httpClientError = await ExecuteFailingAsync(httpClient, context, request);

        // assert
        Assert.Equal(httpClientError, directError);
        Assert.Equal(1, directCount);
        Assert.Equal(2, listener.Count);
        Assert.Single(server.CapturedRequests);
    }

    /// <summary>
    /// Verifies that two queries which get the response have the result that they have without the
    /// direct transport, and that only the first request is sent directly.
    /// </summary>
    private static async Task AssertResultOfHttpClientAsync(string response)
    {
        // arrange
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync();
        await using var server = CreateServer();
        await using var httpClientServer = CreateServer();
        using var handler = new SocketsHttpHandler();
        await using var client = CreateDirectClient(
            SourceSchemaClientCapabilities.Default,
            server.Uri,
            handler,
            new DirectHttp11Pool(CreatePoolKey(server.Uri, handler)),
            CreateHandlerWithoutReuse());
        await using var httpClient = new HttpSourceSchemaClient(
            new DefaultGraphQLHttpClient(
                new HttpClient(CreateHandlerWithoutReuse()),
                disposeInnerClient: true),
            new HttpSourceSchemaClientConfiguration("A", httpClientServer.Uri));

        // act
        var expected = await ExecuteQueryAsync(httpClient, fixture);
        var first = await ExecuteQueryAsync(client, fixture);
        var second = await ExecuteQueryAsync(client, fixture);

        // assert
        Assert.Equal(expected, first);
        Assert.Equal(expected, second);
        Assert.Equal(["direct", "HttpClient", "HttpClient"], server.GetSenders());

        // The server closes each connection, so each request needs a new one.
        static SocketsHttpHandler CreateHandlerWithoutReuse()
            => new() { PooledConnectionLifetime = TimeSpan.Zero };

        LoopbackHttpServer CreateServer()
            => new((stream, request) =>
            {
                if (request.StartsWith("GET ", StringComparison.Ordinal))
                {
                    LoopbackHttpServer.WriteJsonResponse(stream, FieldAnswer);
                }
                else
                {
                    stream.Write(Encoding.ASCII.GetBytes(response));
                }

                return false;
            });
    }

    private static async Task<List<string>> ExecuteQueryAsync(
        HttpSourceSchemaClient client,
        SourceSchemaClientTestFixture fixture)
    {
        var context = fixture.CreateContext();
        context.HasExecutionDeadline = true;
        return await ExecuteBufferedAsync(
            client,
            context,
            CreateRequest(fixture.RootNode, variableCount: 0));
    }

    /// <summary>
    /// Executes a request whose answer has an unexpected root and returns the error message.
    /// </summary>
    private static async Task<string> ExecuteFailingAsync(
        HttpSourceSchemaClient client,
        OperationPlanContext context,
        SourceSchemaClientRequest request)
    {
        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => client
                .ExecuteBufferedAsync(
                    context,
                    request,
                    new ErrorReadingSink(),
                    TestContext.Current.CancellationToken)
                .AsTask());
        return exception.Message;
    }

    // Without a fallback handler every other send fails, so only the direct transport can answer.
    private static HttpSourceSchemaClient CreateDirectClient(
        SourceSchemaClientCapabilities capabilities,
        Uri baseAddress,
        HttpMessageHandler handler,
        DirectHttp11Pool pool,
        HttpMessageHandler? fallbackHandler = null)
    {
        var configuration = new HttpSourceSchemaClientConfiguration(
            "A",
            baseAddress,
            capabilities: capabilities);
        var graphQLClient = new DefaultGraphQLHttpClient(
            new HttpClient(
                fallbackHandler ?? new StaticResponseHandler(
                    () => throw new InvalidOperationException("The direct transport was not used."),
                    "application/json")),
            disposeInnerClient: true);

        return new HttpSourceSchemaClient(
            graphQLClient,
            configuration,
            annotateOperationKind: false,
            aliasBatchQueryCache: null,
            DirectHttp11Client.TryCreate(
                handler,
                baseAddress,
                configuration.DefaultAcceptHeaderValue,
                configuration.BatchingAcceptHeaderValue,
                (_, _) => pool));
    }

    private static DirectHttp11PoolKey CreatePoolKey(Uri uri, SocketsHttpHandler handler)
        => new(
            uri.IdnHost,
            uri.Port,
            handler.MaxConnectionsPerServer,
            handler.ConnectTimeout,
            handler.PooledConnectionLifetime,
            handler.PooledConnectionIdleTimeout);

    private static HttpSourceSchemaClient CreateClient(
        SourceSchemaClientCapabilities capabilities,
        string contentType,
        params string[] documents)
        => CreateClient(
            capabilities,
            () => new MemoryStream(
                contentType == JsonLines
                    ? CreateJsonLines(documents)
                    : Encoding.UTF8.GetBytes(string.Concat(documents))),
            contentType);

    private static HttpSourceSchemaClient CreateClient(
        SourceSchemaClientCapabilities capabilities,
        Func<Stream> createContent,
        string contentType)
    {
        var graphQLClient = new DefaultGraphQLHttpClient(
            new HttpClient(new StaticResponseHandler(createContent, contentType)),
            disposeInnerClient: true);

        return new HttpSourceSchemaClient(
            graphQLClient,
            new HttpSourceSchemaClientConfiguration(
                "A",
                new Uri("http://localhost:5000/graphql"),
                capabilities: capabilities));
    }

    private static HttpSourceSchemaClient CreateSequenceClient(
        SourceSchemaClientCapabilities capabilities,
        params string[] documents)
    {
        var next = 0;

        return CreateClient(
            capabilities,
            () => new MemoryStream(Encoding.UTF8.GetBytes(documents[next++ % documents.Length])),
            "application/json");
    }

    private static byte[] CreateJsonLines(params string[] documents)
    {
        var builder = new StringBuilder();

        foreach (var document in documents)
        {
            builder.Append(document);
            builder.Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static SourceSchemaClientRequest CreateRequest(
        ExecutionNode node,
        int variableCount,
        string? lookupTypeName = null,
        OperationType operationType = OperationType.Query)
    {
        var sourceText = operationType is OperationType.Mutation
            ? "mutation { field }"u8.ToArray()
            : "query { field }"u8.ToArray();
        var variables = ImmutableArray.CreateBuilder<VariableValues>(variableCount);

        for (var i = 0; i < variableCount; i++)
        {
            variables.Add(new VariableValues(new CompactPath([1, ~i]), JsonSegment.Empty));
        }

        return new SourceSchemaClientRequest
        {
            Node = node,
            SchemaName = "A",
            OperationType = operationType,
            OperationSourceText = new OperationSourceText(
                "Op",
                operationType,
                sourceText,
                OperationSourceTextHash.Compute(sourceText)),
            OperationDocument = Utf8GraphQLOperationParser.Parse(sourceText),
            Variables = variables.MoveToImmutable(),
            LookupTypeName = lookupTypeName
        };
    }

    /// <summary>
    /// Creates a client whose result callback adds to <paramref name="seen"/> the path of the
    /// result, and whether the result already held it, so that reading it did not use the store.
    /// </summary>
    private static HttpSourceSchemaClient CreatePathRecordingClient(
        SourceSchemaClientCapabilities capabilities,
        string contentType,
        string response,
        List<(bool IsCreated, string Path)> seen)
    {
        var content = Encoding.UTF8.GetBytes(response);
        var graphQLClient = new DefaultGraphQLHttpClient(
            new HttpClient(new StaticResponseHandler(() => new MemoryStream(content), contentType)),
            disposeInnerClient: true);

        return new HttpSourceSchemaClient(
            graphQLClient,
            new HttpSourceSchemaClientConfiguration(
                "A",
                new Uri("http://localhost:5000/graphql"),
                capabilities: capabilities,
                onSourceSchemaResult: (context, _, result) =>
                {
                    var created = result.RawPath.UnsafeGetBackingArray();
                    var path = result.Path;
                    seen.Add((
                        ReferenceEquals(created, path.UnsafeGetBackingArray()),
                        FormatPath(context, path)));
                }));
    }

    /// <summary>
    /// Creates a request whose variable value set targets the result field <c>field</c> by its
    /// cursor.
    /// </summary>
    private static SourceSchemaClientRequest CreateCursorRequest(
        ExecutionNode node,
        OperationPlanContext context)
    {
        var store = context.GetResultStoreForChildDefer();
        var variables = new VariableValues(default, JsonSegment.Empty)
        {
            PathSource = new TargetCursorPathSource(store, store.Result),
            PathCursor = store.Result.Data.GetProperty("field").Cursor.Value
        };

        return CreateRequest(node, variableCount: 1, lookupTypeName: "Query") with
        {
            Variables = [variables]
        };
    }

    private static string FormatPath(OperationPlanContext context, CompactPath path)
        => path.ToPath(context.OperationPlan.Operation).Print();

    private static SourceSchemaClientRequest CreateUploadRequest(
        ExecutionNode node,
        ChunkedArrayWriter memory,
        int variableCount)
    {
        var request = CreateRequest(node, variableCount);
        var variables = ImmutableArray.CreateBuilder<VariableValues>(variableCount);

        foreach (var variable in request.Variables)
        {
            var start = memory.Position;
            "{}"u8.CopyTo(memory.GetSpan(2));
            memory.Advance(2);
            var values = JsonSegment.Create(memory.GetSequence(start, memory.Position - start));
            variables.Add(variable with { Values = values });
        }

        return request with { RequiresFileUpload = true, Variables = variables.MoveToImmutable() };
    }

    private static async Task<List<string>> ExecuteStreamedAsync(
        HttpSourceSchemaClient client,
        OperationPlanContext context,
        SourceSchemaClientRequest request)
    {
        var sink = new RecordingSink();

        try
        {
            await foreach (var result in client.ExecuteAsync(context, request, TestContext.Current.CancellationToken))
            {
                sink.OnResult(0, result);
            }
        }
        catch (Exception exception)
        {
            sink.OnException(exception);
        }

        return sink.FormatAndDispose();
    }

    private static async Task<List<string>> ExecuteBufferedAsync(
        HttpSourceSchemaClient client,
        OperationPlanContext context,
        SourceSchemaClientRequest request)
    {
        var sink = new RecordingSink();

        try
        {
            await client.ExecuteBufferedAsync(context, request, sink, TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            sink.OnException(exception);
        }

        return sink.FormatAndDispose();
    }

    private static async Task<List<string>> ExecuteBatchStreamedAsync(
        HttpSourceSchemaClient client,
        OperationPlanContext context,
        ImmutableArray<SourceSchemaClientRequest> requests)
    {
        var sink = new RecordingSink();

        try
        {
            await foreach (var batchResult in client.ExecuteBatchAsync(
                context,
                requests,
                TestContext.Current.CancellationToken))
            {
                sink.OnResult(batchResult.RequestIndex, batchResult.Result);
            }
        }
        catch (Exception exception)
        {
            sink.OnException(exception);
        }

        return sink.FormatAndDispose();
    }

    private static async Task<List<string>> ExecuteBatchBufferedAsync(
        HttpSourceSchemaClient client,
        OperationPlanContext context,
        ImmutableArray<SourceSchemaClientRequest> requests)
    {
        var sink = new RecordingSink();

        try
        {
            await client.ExecuteBatchBufferedAsync(context, requests, sink, TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            sink.OnException(exception);
        }

        return sink.FormatAndDispose();
    }

    private sealed class RecordingSink(
        int stopAfter = int.MaxValue,
        bool acceptsAliasBatches = false)
        : ISourceSchemaResultSink
    {
        private readonly List<(int RequestIndex, SourceSchemaResult Result)> _results = [];
        private Exception? _exception;

        public bool AcceptsAliasBatches => acceptsAliasBatches;

        /// <summary>
        /// Gets how many alias batches this sink was offered. It takes none of them.
        /// </summary>
        public int AliasBatchOfferCount { get; private set; }

        public bool TryOnAliasBatchNoErrors(
            SourceResultDocument document,
            ReadOnlySpan<AliasBatchItem> items,
            AliasBatchMergeItem[] mergeItems,
            int count)
        {
            AliasBatchOfferCount++;
            return false;
        }

        public bool OnResult(int requestIndex, SourceSchemaResult result)
        {
            _results.Add((requestIndex, result));
            return _results.Count < stopAfter;
        }

        public void OnException(Exception exception) => _exception = exception;

        public List<string> Format()
        {
            var lines = new List<string>();

            foreach (var (requestIndex, result) in _results)
            {
                lines.Add($"{requestIndex} {FormatPath(result.Path)} {FormatData(result)}");
            }

            if (_exception is not null)
            {
                lines.Add($"{_exception.GetType().Name}: {_exception.Message}");
            }

            return lines;
        }

        public List<string> FormatAndDispose()
        {
            var lines = Format();
            DisposeResults();
            return lines;
        }

        public void DisposeResults()
        {
            foreach (var (_, result) in _results)
            {
                result.Dispose();
            }

            _results.Clear();
        }

        private static string FormatPath(CompactPath path)
        {
            if (path.IsRoot)
            {
                return "root";
            }

            var builder = new StringBuilder();

            foreach (var segment in path.Segments)
            {
                builder.Append('[');
                builder.Append(~segment);
                builder.Append(']');
            }

            return builder.ToString();
        }

        private static string FormatData(SourceSchemaResult result)
        {
            if (result.LookupData is { } lookupData)
            {
                return lookupData.GetRawText();
            }

            if (result.Data.ValueKind is JsonValueKind.Object)
            {
                return result.Data.GetRawText();
            }

            return result.Errors is null ? "none" : "errors";
        }
    }

    /// <summary>
    /// Reads the errors of a result before it takes the result, like the sinks of the plan nodes.
    /// </summary>
    private sealed class ErrorReadingSink : ISourceSchemaResultSink
    {
        public bool AcceptsAliasBatches => true;

        public bool OnResult(int requestIndex, SourceSchemaResult result)
            => result.Errors is null;
    }

    /// <summary>
    /// Counts the documents that are disposed by the async flow that created the listener.
    /// </summary>
    private sealed class DisposedDocumentListener : EventListener
    {
        private const int MetaDbDisposedEventId = 2;
        private readonly AsyncLocal<bool> _isOwnFlow = new();
        private int _count;

        public DisposedDocumentListener()
        {
            _isOwnFlow.Value = true;
            EnableEvents(MetaDbEventSource.Log, EventLevel.Informational);
        }

        public int Count => Volatile.Read(ref _count);

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == MetaDbDisposedEventId && _isOwnFlow.Value)
            {
                Interlocked.Increment(ref _count);
            }
        }
    }

    private sealed class EmptyFileLookup : IFileLookup
    {
        public bool TryGetFile(string name, [NotNullWhen(true)] out IFile? file)
        {
            file = null;
            return false;
        }
    }

    private sealed class StaticResponseHandler(Func<Stream> createContent, string contentType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var content = new StreamContent(createContent());
            content.Headers.TryAddWithoutValidation("Content-Type", contentType + "; charset=utf-8");

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>
    /// Sets the state of a request before it delegates the send, and the received hook while the
    /// inner client is sending.
    /// </summary>
    private sealed class LateHookGraphQLHttpClient : GraphQLHttpClient
    {
        private readonly DefaultGraphQLHttpClient _innerClient;
        private GraphQLHttpRequest? _request;

        public LateHookGraphQLHttpClient(string response)
        {
            var handler = new StaticResponseHandler(
                () =>
                {
                    _request!.OnMessageReceived =
                        (_, message, _) => ReceivedStatusCode = message.StatusCode;
                    return new MemoryStream(Encoding.UTF8.GetBytes(response));
                },
                "application/json");
            _innerClient = new DefaultGraphQLHttpClient(new HttpClient(handler));
        }

        public System.Net.HttpStatusCode? ReceivedStatusCode { get; private set; }

        public override Task<GraphQLHttpResponse> SendAsync(
            GraphQLHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            request.State = new RequestCallbackState();
            _request = request;
            return _innerClient.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _innerClient.Dispose();
            }
        }
    }

    private sealed class TrackingStream(byte[] content) : MemoryStream(content)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingStream(byte[] prefix) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position == prefix.Length)
            {
                throw new IOException("The connection was reset.");
            }

            var length = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.AsSpan(_position, length).CopyTo(buffer);
            _position += length;
            return length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
