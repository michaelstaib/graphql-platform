using System.Buffers;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class SourceResultDocumentTokenizerTests
{
    [Theory]
    [MemberData(nameof(StitchedInputs))]
    public void Parse_Should_ReturnTemporaryBuffers_When_ParsingEnds(string input, bool accepted)
    {
        // arrange
        var bytes = Encoding.UTF8.GetBytes(input);
        var (segments, usedChunks, lastLength) = CreateSegments(bytes, ChunkLayout.Separate);
        using var arena = new MemoryArena();
        var pool = new TrackingArrayPool();

        // act
        var exception = Record.Exception(() =>
        {
            using var document = SourceResultDocument.ParseFilled(arena, segments, usedChunks, lastLength, pool);
        });
        arena.Seal();

        // assert
        if (accepted)
        {
            Assert.Null(exception);
        }
        else
        {
            Assert.IsType<JsonException>(exception, exactMatch: false);
        }

        Assert.True(pool.RentCount > 0);
        Assert.Equal(pool.RentCount, pool.ReturnCount);
        Assert.Empty(pool.Outstanding);
    }

    [Fact]
    public void Parse_Should_KeepTokenRowsInSpareRoom_When_CurrentPageIsFull()
    {
        // arrange
        // the block keeps 24 KB of room, and the token rows take four chunks of 15 KB in total
        var values = string.Join(',', Enumerable.Repeat(1, 1000));
        var bytes = Encoding.UTF8.GetBytes("[" + values + "]");
        using var arena = new MemoryArena();
        arena.Rent(8 * 1024);
        arena.Rent(74 * 1024);
        arena.Rent(54 * 1024);

        // act
        using var document = SourceResultDocument.ParseFilled(
            arena,
            [new MemorySegment(bytes, 0, bytes.Length)],
            usedChunks: 1,
            lastLength: bytes.Length);
        arena.Seal();

        // assert
        Assert.Equal(1000, document.Root.GetArrayLength());
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1024, 0)]
    [InlineData(1024, (30 * 1024) + 512)]
    public void Parse_Should_NotRentTemporaryBuffer_When_ArenaHasSpareRoom(
        int detachedBytes,
        int rentedBytes)
    {
        // arrange
        // the first block keeps 2048 bytes of room, which is enough for one of the two data chunks
        var bytes = Encoding.UTF8.GetBytes("[" + new string('1', 3000) + "]");
        using var arena = new MemoryArena();
        arena.Rent(30 * 1024);
        arena.Rent(64 * 1024);
        arena.Rent(64 * 1024);
        arena.RentDetached(detachedBytes);
        arena.Rent(rentedBytes);
        var segments = arena.RentSegmentTable(2);
        segments[0] = arena.Rent(SourceResultDocument.GetDataChunkSize(0));
        segments[1] = arena.Rent(SourceResultDocument.GetDataChunkSize(1));
        var lastLength = bytes.Length - segments[0].Length;
        bytes.AsSpan(0, segments[0].Length).CopyTo(segments[0].Span);
        bytes.AsSpan(segments[0].Length).CopyTo(segments[1].Span);
        var pool = new TrackingArrayPool();

        // act
        using var document = SourceResultDocument.ParseFilled(
            arena,
            segments,
            usedChunks: 2,
            lastLength,
            pool);
        var rawText = document.Root.GetRawText();
        arena.Seal();

        // assert
        Assert.Equal(Encoding.UTF8.GetString(bytes), rawText);
        Assert.Equal(0, pool.RentCount);
    }

    public static TheoryData<string, bool> StitchedInputs()
    {
        var number = new string('1', 3000);

        return new TheoryData<string, bool>
        {
            { "[" + number + "]", true },
            { "{\"n\":" + number + "}trailing", true },
            { "[" + number + ",]", false },
            { "[" + number + "x]", false },
            { "{\"n\":" + number, false },
            { "{\"n\":" + number + ",\"s\":\"\\u12", false },
            { "[" + number + ",\"" + new string('s', 16000), false },
            { "[" + number + "," + new string('[', 64) + new string(']', 64) + "]", false }
        };
    }

    private sealed class TrackingArrayPool : ArrayPool<byte>
    {
        public HashSet<byte[]> Outstanding { get; } = [];

        public int RentCount { get; private set; }

        public int ReturnCount { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength];
            Outstanding.Add(buffer);
            RentCount++;
            return buffer;
        }

        public override void Return(byte[] array, bool clearArray)
        {
            if (clearArray)
            {
                array.AsSpan().Clear();
            }

            Outstanding.Remove(array);
            ReturnCount++;
        }
    }
}
