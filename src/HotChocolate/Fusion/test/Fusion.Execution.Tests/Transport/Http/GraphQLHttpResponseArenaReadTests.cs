using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Transport.Http;

namespace HotChocolate.Fusion.Transport;

public sealed class GraphQLHttpResponseArenaReadTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(128, 1, false)]
    [InlineData(1024, 1024, false)]
    [InlineData(1025, 1024, false)]
    [InlineData(3072, 4096, false)]
    [InlineData(3073, 4096, false)]
    [InlineData(32768, 4096, false)]
    [InlineData(3073, 137, true)]
    public async Task ReadAsResult_Should_PreservePayload_When_ReadsAreFragmented(
        int payloadLength,
        int fragmentLength,
        bool asynchronous)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), fragmentLength, asynchronous);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(payloadLength, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(137, "")]
    [InlineData(137, " \r\n")]
    [InlineData(4096, "")]
    [InlineData(4096, " \r\n")]
    public async Task ReadAsResult_Should_NotAwaitEndOfBody_When_RootValueHasEnded(
        int fragmentLength,
        string trailer)
    {
        // arrange
        var payload = CreatePayload(3073);
        var endOfBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload + trailer), fragmentLength, asynchronous: true)
        {
            EndOfBody = endOfBody.Task
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response
            .ReadAsResultAsync(arena, TestContext.Current.CancellationToken)
            .AsTask()
            .WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.False(stream.EndOfBodyRequested);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task ReadAsResult_Should_ReadToEndOfBody_When_DataFollowsRootValueInSameRead()
    {
        // arrange
        var payload = Encoding.UTF8.GetBytes("{\"data\":{}} {\"data\":{}}");
        var stream = new FragmentedStream(payload, 4096, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload.Length, stream.BytesRead);
        Assert.Equal(2, stream.ReadCount);
    }

    [Fact]
    public async Task ReadAsResult_Should_NotAwaitEndOfBody_When_PayloadIsSplitAtAnyPosition()
    {
        // arrange
        var payload = CreateTrickyPayload();
        var bytes = Encoding.UTF8.GetBytes(payload + " \r\n");
        var failedSplits = new List<int>();

        // act
        for (var split = 1; split <= bytes.Length; split++)
        {
            var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false)
            {
                SplitPosition = split,
                EndOfBody = Task.CompletedTask
            };
            using var response = CreateResponse(stream, contentLength: null, "utf-8");
            using var arena = new MemoryArena();
            using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
            arena.Seal();

            // The read that holds the end of the root value and only whitespace after it is the last read.
            var expectedBytesRead = split >= payload.Length ? split : bytes.Length;

            if (document.Root.GetRawText() != payload
                || stream.BytesRead != expectedBytesRead
                || stream.EndOfBodyRequested)
            {
                failedSplits.Add(split);
            }
        }

        // assert
        Assert.Empty(failedSplits);
    }

    [Fact]
    public async Task ReadAsResult_Should_NotReadNextFragment_When_RootValueEndsAtReadBoundary()
    {
        // arrange
        const string root = "{\"data\":{}}";
        var payload = Encoding.UTF8.GetBytes(root + " {\"data\":{}}");
        var stream = new FragmentedStream(payload, 4096, asynchronous: false)
        {
            SplitPosition = root.Length
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(root, document.Root.GetRawText());
        Assert.Equal(root.Length, stream.BytesRead);
        Assert.Equal(1, stream.ReadCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public async Task ReadAsResult_Should_NotAwaitEndOfBody_When_RootValueIsArray(int fragmentLength)
    {
        // arrange
        const string payload = "[{\"data\":\"]\"},[1,[2]],\"\\\"]\"]";
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload + "\n"), fragmentLength, asynchronous: false)
        {
            EndOfBody = Task.CompletedTask
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.False(stream.EndOfBodyRequested);
    }

    [Theory]
    [InlineData("\"{\\\"data\\\":{}}\"")]
    [InlineData("\"}\"")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("null")]
    public async Task ReadAsResult_Should_ReadToEndOfBody_When_RootValueIsScalar(string payload)
    {
        // arrange
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), 4096, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(payload.Length, stream.BytesRead);
        Assert.Equal(2, stream.ReadCount);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReadAsResult_Should_ReadToEndOfBody_When_ResponseIsNotHttp1(int majorVersion)
    {
        // arrange
        var payload = CreatePayload(512);
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), 4096, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        response.HttpResponseMessage.Version = new Version(majorVersion, 0);
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(2, stream.ReadCount);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(137)]
    [InlineData(4096)]
    [InlineData(int.MaxValue)]
    public async Task ReadAsResult_Should_ReadToEndOfBody_When_ContentLengthIsDeclared(int fragmentLength)
    {
        // arrange
        var payload = CreatePayload(20_000);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, fragmentLength, asynchronous: false)
        {
            EndOfBody = Task.CompletedTask
        };
        using var response = CreateResponse(stream, bytes.Length, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.True(stream.EndOfBodyRequested);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(32768)]
    public async Task ReadAsResult_Should_PreservePayload_When_ContentLengthIsDeclared(int contentLength)
    {
        // arrange
        var payload = CreatePayload(128);
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), 31, asynchronous: false);
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task ReadAsResult_Should_NotIssueZeroByteReads_When_ContentLengthIsDeclared()
    {
        // arrange
        var payload = CreatePayload(128);
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), 31, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: 128, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(0, stream.ZeroByteReads);
    }

    [Theory]
    [InlineData(128, 0, int.MaxValue)]
    [InlineData(128, 1, int.MaxValue)]
    [InlineData(40_000, 3_071, 4096)]
    [InlineData(40_000, 3_072, 4096)]
    [InlineData(40_000, 39_999, int.MaxValue)]
    [InlineData(40_000, 39_999, 137)]
    [InlineData(150_000, 20_000, 4096)]
    [InlineData(140_000, 131_071, int.MaxValue)]
    public async Task ReadAsResult_Should_PreservePayload_When_BodyIsLongerThanDeclared(
        int payloadLength,
        int contentLength,
        int fragmentLength)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, fragmentLength, asynchronous: false);
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(payloadLength, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(16 * 1024)]
    [InlineData((16 * 1024) + 1)]
    [InlineData(JsonMemory.BufferSize - 1)]
    [InlineData(JsonMemory.BufferSize)]
    [InlineData(JsonMemory.BufferSize + 1)]
    public async Task ReadAsResult_Should_PreservePayload_When_DeclaredLengthIsNearALimit(
        int payloadLength)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(payloadLength, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(20_000)]
    [InlineData(100_000)]
    [InlineData(JsonMemory.BufferSize - 1)]
    public async Task ReadAsResult_Should_ReadBodyWithOneRead_When_ContentLengthIsDeclared(
        int payloadLength)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        // the first read takes the whole body and the second read finds the end of the body
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(2, stream.ReadCount);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(100_000)]
    public async Task ReadAsResult_Should_RentOneByteMoreThanDeclared_When_ContentLengthIsDeclared(
        int payloadLength)
    {
        // arrange
        var bytes = Encoding.UTF8.GetBytes(CreatePayload(payloadLength));
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        var rentedBytes = arena.Rent(1).Offset;
        arena.Seal();

        // assert
        // the token rows of the document take 1024 bytes
        Assert.Equal(payloadLength + 1 + 1024, rentedBytes);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public async Task ReadAsResult_Should_ReadBodyIntoOneChunk_When_ArenaStandsOnBlock()
    {
        // arrange
        const int payloadLength = 74 * 1024;
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();
        arena.Rent(100);

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        var bytesOnNewPage = arena.Rent(1).Offset;
        arena.Seal();

        // assert
        // the second read finds the end of the body, and the last 1024 bytes hold the token rows
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(2, stream.ReadCount);
        Assert.Equal(payloadLength + 1 + 1024, bytesOnNewPage);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public async Task ReadAsResult_Should_ReadBodyIntoOneChunk_When_DetachedSlabReplacedBlock()
    {
        // arrange
        // the detached slab fills the rest of the block, and the large page is full
        const int payloadLength = 100_000;
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();
        arena.Rent(16 * 1024);
        arena.Rent(64 * 1024);
        arena.Rent(64 * 1024);
        arena.RentDetached(16 * 1024);

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        var bytesOnNewPage = arena.Rent(1).Offset;
        arena.Seal();

        // assert
        // the arena holds one block and two large pages, and the token rows take 1024 bytes
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(2, stream.ReadCount);
        Assert.Equal(payloadLength + 1 + 1024, bytesOnNewPage);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(new[] { 7167, 106_495, 24_575, 102_399 }, 4)]
    [InlineData(new[] { 29_695, 129_023, 1023, 32_767, 107_519, 67_583 }, 5)]
    public async Task ReadAsResult_Should_ReadLastBodyIntoOneChunk_When_BodiesShareAnArena(
        int[] payloadLengths,
        int expectedPageCount)
    {
        // arrange
        // the last body gets a chunk of its own only when the arena stands on a block or has room
        var payloads = payloadLengths.Select(CreatePayload).ToArray();
        using var arena = new MemoryArena();
        var results = new List<string>();
        var lastReadCount = 0;

        // act
        foreach (var payload in payloads)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
            using var response = CreateResponse(stream, bytes.Length, "utf-8");
            using var document = await response.ReadAsResultAsync(
                arena,
                TestContext.Current.CancellationToken);
            results.Add(document.Root.GetRawText());
            lastReadCount = stream.ReadCount;
        }

        arena.Seal();

        // assert
        Assert.Equal(payloads, results);
        Assert.Equal(2, lastReadCount);
        Assert.Equal(expectedPageCount, arena.RentedPageCount);
    }

    [Fact]
    public async Task ReadAsResult_Should_RentOnlyDataChunks_When_ArenaHasNoCurrentPage()
    {
        // arrange
        var payload = CreatePayload(100_000);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, bytes.Length, "utf-8");
        using var arena = new MemoryArena();
        var recordingArena = new RecordingMemoryArena(arena);

        // act
        using var document = await response.ReadAsResultAsync(
            recordingArena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        // the last rental holds the token rows of the document
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(
            [1024, 2048, 4096, 8192, 16_384, 32_768, 32_768, 32_768, 1024],
            recordingArena.RentedSizes);
    }

    [Fact]
    public async Task ReadAsResult_Should_UseRestOfPage_When_ResultsShareAnArena()
    {
        // arrange
        // only one result of this length fits on an arena page in one piece
        var payload = CreatePayload(70 * 1024);
        var bytes = Encoding.UTF8.GetBytes(payload);
        using var arena = new MemoryArena();
        var results = new List<string>();

        // act
        for (var i = 0; i < 5; i++)
        {
            var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
            using var response = CreateResponse(stream, bytes.Length, "utf-8");
            using var document = await response.ReadAsResultAsync(
                arena,
                TestContext.Current.CancellationToken);
            results.Add(document.Root.GetRawText());
        }

        arena.Seal();

        // assert
        // the arena holds four blocks of 32 KB and three pages of 128 KB
        Assert.All(results, result => Assert.Equal(payload, result));
        Assert.Equal(7, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(16 * 1024, (16 * 1024) + 1 + 1024)]
    [InlineData((16 * 1024) + 1, 8192 + 16_384 + 1024)]
    public async Task ReadAsResult_Should_KeepOnlySmallResultWhole_When_PageHasNoRoom(
        int payloadLength,
        int expectedBytesOnNewPage)
    {
        // arrange
        // the rest of the page has room for the first three data chunks but not for the result
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, payloadLength, "utf-8");
        using var arena = new MemoryArena();
        arena.Rent(JsonMemory.BufferSize - 8192);

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        var bytesOnNewPage = arena.Rent(1).Offset;
        arena.Seal();

        // assert
        // the last 1024 bytes hold the token rows of the document
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(expectedBytesOnNewPage, bytesOnNewPage);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3073)]
    public async Task ReadAsResult_Should_NotReadStream_When_CanceledDuringRental(
        int? contentLength)
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        var bytes = Encoding.UTF8.GetBytes(CreatePayload(3073));
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false)
        {
            IgnoreCancellation = true
        };
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();
        var cancelingArena = new RecordingMemoryArena(arena) { AfterRent = cancellation.Cancel };

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(cancelingArena, cancellation.Token));
        arena.Seal();

        // assert
        Assert.IsType<OperationCanceledException>(exception);
        Assert.Single(cancelingArena.RentedSizes);
        Assert.Equal(0, stream.ReadCount);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task ReadAsResult_Should_NotRentMemory_When_RequestIsAlreadyCanceled()
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var bytes = Encoding.UTF8.GetBytes(CreatePayload(200));
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, bytes.Length, "utf-8");
        using var arena = new MemoryArena();
        var recordingArena = new RecordingMemoryArena(arena);

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(recordingArena, cancellation.Token));

        // assert
        Assert.IsType<OperationCanceledException>(exception, exactMatch: false);
        Assert.Empty(recordingArena.RentedSizes);
    }

    [Theory]
    [InlineData(1025, null)]
    [InlineData(1024, 1023)]
    [InlineData(1024, 1024)]
    [InlineData(1024, 1500)]
    [InlineData(5000, 2000)]
    public async Task ReadAsResult_Should_KeepOnlyTheBody_When_RentedMemoryHoldsOtherBytes(
        int payloadLength,
        int? contentLength)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false);
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            new RecordingMemoryArena(arena),
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.ToString());
    }

    [Fact]
    public async Task ReadAsResult_Should_RentOnlyDataChunks_When_DeclaredBodyIsTranscoded()
    {
        // arrange
        // one character takes a byte more in UTF-8 than in ISO-8859-1, and a UTF-8 body of this
        // length is read as a whole into any arena
        var payload = "{\"data\":{\"value\":\"é" + new string('a', 4_980) + "\"}}";
        var bytes = Encoding.Latin1.GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, bytes.Length, "iso-8859-1");
        using var arena = new MemoryArena();
        var recordingArena = new RecordingMemoryArena(arena);

        // act
        using var document = await response.ReadAsResultAsync(
            recordingArena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        // the last rental holds the token rows of the document
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal([1024, 2048, 4096, 1024], recordingArena.RentedSizes);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(6_000)]
    [InlineData(10_000)]
    [InlineData(50_000)]
    public async Task ReadAsResult_Should_TranscodePayload_When_DeclaredLengthIsWrong(
        int contentLength)
    {
        // arrange
        // every declared length differs from the ISO-8859-1 body and from the UTF-8 payload
        var payload = "{\"data\":{\"value\":\"" + new string('é', 4096) + "\"}}";
        var bytes = Encoding.Latin1.GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, contentLength, "iso-8859-1");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(bytes.Length, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData("utf-16", 4096)]
    [InlineData("iso-8859-1", 4096)]
    [InlineData("iso-8859-1", 100_000)]
    public async Task ReadAsResult_Should_TranscodePayload_When_DecodedLengthIsNotTheDeclaredLength(
        string charset,
        int valueLength)
    {
        // arrange
        // the UTF-8 payload is shorter than the UTF-16 body and longer than the ISO-8859-1 body
        var value = new string('é', valueLength);
        var payload = "{\"data\":{\"value\":\"" + value + "\"}}";
        var bytes = Encoding.GetEncoding(charset).GetBytes(payload);
        var stream = new FragmentedStream(bytes, 4096, asynchronous: false);
        using var response = CreateResponse(stream, bytes.Length, charset);
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(
            arena,
            TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(payload, document.Root.GetRawText());
        Assert.Equal(bytes.Length, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4096)]
    public async Task ReadAsResult_Should_TranscodePayload_When_ResponseUsesUtf16(int fragmentLength)
    {
        // arrange
        var value = string.Concat(Enumerable.Repeat("é🔭", 4096));
        var payload = "{\"data\":{\"value\":\"" + value + "\"}}";
        var stream = new FragmentedStream(Encoding.Unicode.GetBytes(payload), fragmentLength, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: null, "utf-16");
        using var arena = new MemoryArena();

        // act
        using var document = await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken);
        arena.Seal();

        // assert
        Assert.Equal(value, document.Root.GetProperty("data").GetProperty("value").GetString());
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"data\":")]
    public async Task ReadAsResult_Should_DisposeStream_When_PayloadIsInvalid(string payload)
    {
        // arrange
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(payload), 3, asynchronous: false);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken));
        arena.Seal();

        // assert
        Assert.IsType<JsonException>(exception, exactMatch: false);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task ReadAsResult_Should_DisposeStream_When_ReadIsCanceled()
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(CreatePayload(3073)), 137, asynchronous: true)
        {
            BeforeRead = position =>
            {
                if (position > 0)
                {
                    cancellation.Cancel();
                }
            }
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        using var arena = new MemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, cancellation.Token));
        arena.Seal();

        // assert
        Assert.IsType<OperationCanceledException>(exception, exactMatch: false);
        Assert.Equal(137, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3073)]
    public async Task ReadAsResult_Should_ObserveCancellation_When_StreamIgnoresToken(
        int? contentLength)
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        var stream = new FragmentedStream(Encoding.UTF8.GetBytes(CreatePayload(3073)), 137, asynchronous: false)
        {
            IgnoreCancellation = true,
            AfterRead = _ => cancellation.Cancel()
        };
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
        {
            using var document = await response.ReadAsResultAsync(arena, cancellation.Token);
        });
        arena.Seal();

        // assert
        var canceled = Assert.IsType<OperationCanceledException>(exception);
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(137, stream.BytesRead);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3073)]
    public async Task ReadAsResult_Should_ObserveReadFailure_When_DeclaredBodyHasArrived(
        int contentLength)
    {
        // arrange
        var bytes = Encoding.UTF8.GetBytes(CreatePayload(3073));
        var expected = new IOException("The final body read failed.");
        var stream = new FragmentedStream(bytes, int.MaxValue, asynchronous: false)
        {
            BeforeRead = position =>
            {
                if (position == bytes.Length)
                {
                    throw expected;
                }
            }
        };
        using var response = CreateResponse(stream, contentLength, "utf-8");
        using var arena = new MemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken));
        var rental = arena.Rent(16);
        arena.Seal();

        // assert
        Assert.Same(expected, exception);
        Assert.True(stream.IsDisposed);
        Assert.Equal(16, rental.Length);
    }

    [Fact]
    public async Task ReadAsResult_Should_ObserveCancellation_When_FullCapacityRequiresEofProbe()
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        var capacity = 0L;
        for (var i = 0; i < SourceResultDocument.DataMaxChunks; i++)
        {
            capacity += SourceResultDocument.GetDataChunkSize(i);
        }
        var stream = new CapacityReadStream(capacity, new IOException("The EOF probe must not be read."))
        {
            AfterRead = position =>
            {
                if (position == capacity)
                {
                    cancellation.Cancel();
                }
            }
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        var arena = new UnparsedMemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, cancellation.Token));

        // assert
        var canceled = Assert.IsType<OperationCanceledException>(exception);
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(capacity, stream.BytesRead);
    }

    [Fact]
    public async Task ReadAsResult_Should_ObserveReadFailure_When_FullCapacityRequiresEofProbe()
    {
        // arrange
        var capacity = 0L;
        for (var i = 0; i < SourceResultDocument.DataMaxChunks; i++)
        {
            capacity += SourceResultDocument.GetDataChunkSize(i);
        }
        var expected = new IOException("The final body read failed.");
        var stream = new CapacityReadStream(capacity, expected);
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        var arena = new UnparsedMemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken));

        // assert
        Assert.Same(expected, exception);
        Assert.Equal(capacity, stream.BytesRead);
    }

    [Fact]
    public async Task ReadAsResult_Should_NotProbeForEndOfBody_When_RootValueEndsAtFullCapacity()
    {
        // arrange
        var capacity = 0L;
        for (var i = 0; i < SourceResultDocument.DataMaxChunks; i++)
        {
            capacity += SourceResultDocument.GetDataChunkSize(i);
        }
        var stream = new CapacityReadStream(capacity, new IOException("The EOF probe must not be read."))
        {
            WritesRootValue = true
        };
        using var response = CreateResponse(stream, contentLength: null, "utf-8");
        var arena = new UnparsedMemoryArena();

        // act
        var exception = await Record.ExceptionAsync(async () =>
            await response.ReadAsResultAsync(arena, TestContext.Current.CancellationToken));

        // assert
        // The payload is read in full and cannot be parsed.
        Assert.IsType<JsonException>(exception, exactMatch: false);
        Assert.Equal(capacity, stream.BytesRead);
    }

    private static string CreateTrickyPayload()
    {
        var text = new string('a', 250);
        var payload =
            "{\"data\":{\"a\":\"" + text + "}{][\\\"\",\"b\":\"" + text + "]}\\\\\","
            + "\"c\":[1,{\"d\":\"\\\\\\\"" + text + "\"},[[]]],\"e\":\"\\n" + text + text + "\","
            + "\"f\":[[[{\"" + text + "}]\":[]}]]]}}";
        using var validated = JsonDocument.Parse(payload);
        return payload;
    }

    private static string CreatePayload(int length)
    {
        const string prefix = "{\"data\":{\"value\":\"";
        const string suffix = "\"}}";

        // neighboring bytes differ, so a lost, repeated or shifted byte changes the payload
        var value = Enumerable
            .Range(0, length - prefix.Length - suffix.Length)
            .Select(i => (char)('a' + (i % 23)));
        return prefix + string.Concat(value) + suffix;
    }

    private static GraphQLHttpResponse CreateResponse(Stream stream, long? contentLength, string charset)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/graphql-response+json")
        {
            CharSet = charset
        };
        message.Content.Headers.ContentLength = contentLength;
        return new GraphQLHttpResponse(message);
    }

    private sealed class FragmentedStream(byte[] payload, int fragmentLength, bool asynchronous) : Stream
    {
        public int BytesRead { get; private set; }

        public int ZeroByteReads { get; private set; }

        public int ReadCount { get; private set; }

        public bool IsDisposed { get; private set; }

        public bool EndOfBodyRequested { get; private set; }

        public Task? EndOfBody { get; init; }

        public Action<int>? BeforeRead { get; init; }

        public Action<int>? AfterRead { get; init; }

        public bool IgnoreCancellation { get; init; }

        public int? SplitPosition { get; init; }

        public override bool CanRead => !IsDisposed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (asynchronous)
            {
                await Task.Yield();
            }

            if (buffer.IsEmpty)
            {
                ZeroByteReads++;
            }

            BeforeRead?.Invoke(BytesRead);
            if (!IgnoreCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (EndOfBody is not null && BytesRead == payload.Length)
            {
                EndOfBodyRequested = true;
                await EndOfBody;
            }
            ReadCount++;
            var length = Math.Min(Math.Min(buffer.Length, fragmentLength), payload.Length - BytesRead);
            if (SplitPosition > BytesRead)
            {
                length = Math.Min(length, SplitPosition.Value - BytesRead);
            }
            payload.AsMemory(BytesRead, length).CopyTo(buffer);
            BytesRead += length;
            AfterRead?.Invoke(BytesRead);
            return length;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnparsedMemoryArena : IMemoryArena
    {
        private readonly byte[] _buffer = new byte[128 * 1024];

        public MemorySegment Rent(int size) => new(_buffer, 0, size);

        public MemorySegment[] RentSegmentTable(int minLength) => new MemorySegment[minLength];

        public void GrowSegmentTable(ref MemorySegment[] table) => Array.Resize(ref table, table.Length * 2);
    }

    private sealed class RecordingMemoryArena(IMemoryArena inner) : IMemoryArena
    {
        public List<int> RentedSizes { get; } = [];

        public Action? AfterRent { get; init; }

        public MemorySegment Rent(int size)
        {
            RentedSizes.Add(size);
            var segment = inner.Rent(size);

            // a page from the pool still holds the bytes of its previous user
            segment.Span.Fill((byte)'x');
            AfterRent?.Invoke();
            return segment;
        }

        public MemorySegment[] RentSegmentTable(int minLength) => inner.RentSegmentTable(minLength);

        public void GrowSegmentTable(ref MemorySegment[] table)
            => inner.GrowSegmentTable(ref table);
    }

    private sealed class CapacityReadStream(long capacity, IOException exception) : Stream
    {
        public long BytesRead { get; private set; }
        public Action<long>? AfterRead { get; init; }
        public bool WritesRootValue { get; init; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BytesRead == capacity)
            {
                throw exception;
            }

            var count = (int)Math.Min(buffer.Length, capacity - BytesRead);
            if (WritesRootValue)
            {
                // The body is an object without properties that is as long as the capacity.
                var body = buffer.Span[..count];
                body.Fill((byte)' ');
                if (BytesRead == 0)
                {
                    body[0] = (byte)'{';
                }
                if (BytesRead + count == capacity)
                {
                    body[^1] = (byte)'}';
                }
            }
            BytesRead += count;
            AfterRead?.Invoke(BytesRead);
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
