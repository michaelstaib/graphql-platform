using System.Net;
using System.Text;

namespace HotChocolate.Transport.Http.Tests;

public class HttpTransportUtilitiesTests
{
    [Theory]
    [InlineData("utf-8")]
    [InlineData("UTF-8")]
    [InlineData("Utf-8")]
    [InlineData("\"utf-8\"")]
    [InlineData("\"UTF-8\"")]
    public void GetEncoding_Should_ReturnUtf8_When_CharsetIsUtf8(string charset)
    {
        // act
        var encoding = HttpTransportUtilities.GetEncoding(charset);

        // assert
        Assert.Same(Encoding.UTF8, encoding);
        Assert.False(HttpTransportUtilities.NeedsTranscoding(encoding));
    }

    [Fact]
    public void GetEncoding_Should_ReturnNull_When_CharsetIsNull()
    {
        // act
        var encoding = HttpTransportUtilities.GetEncoding(null);

        // assert
        Assert.Null(encoding);
        Assert.False(HttpTransportUtilities.NeedsTranscoding(encoding));
    }

    [Theory]
    [InlineData("iso-8859-1", 28591)]
    [InlineData("\"iso-8859-1\"", 28591)]
    [InlineData("utf-16", 1200)]
    public void GetEncoding_Should_ReturnMatchingEncoding_When_CharsetIsNotUtf8(
        string charset,
        int expectedCodePage)
    {
        // act
        var encoding = HttpTransportUtilities.GetEncoding(charset);

        // assert
        Assert.NotNull(encoding);
        Assert.Equal(expectedCodePage, encoding.CodePage);
        Assert.True(HttpTransportUtilities.NeedsTranscoding(encoding));
    }

    [Fact]
    public void NeedsTranscoding_Should_ReturnFalse_When_EncodingIsCustomUtf8Instance()
    {
        // arrange
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // act
        var needsTranscoding = HttpTransportUtilities.NeedsTranscoding(encoding);

        // assert
        Assert.False(needsTranscoding);
    }

    [Fact]
    public async Task PostAsync_Should_ReusePooledWriterWithoutStaleBytes_When_RequestsVaryInSize()
    {
        // arrange
        var capturedBodies = new List<string>();
        using var handler = new CaptureHandler(capturedBodies);
        using var httpClient = new HttpClient(handler);
        using var client = new DefaultGraphQLHttpClient(httpClient);
        var ct = TestContext.Current.CancellationToken;
        var largeComment = new string('x', 20_000);
        var largeQuery = $$"""{ __typename # {{largeComment}}""" + "\n}";

        // act
        using var r1 = await client.PostAsync("{ a }", "http://localhost:5000/graphql", ct);
        using var r2 = await client.PostAsync(largeQuery, "http://localhost:5000/graphql", ct);
        using var r3 = await client.PostAsync("{ b }", "http://localhost:5000/graphql", ct);

        // assert
        Assert.Equal(
            [
                """{"query":"{ a }"}""",
                "{\"query\":\"{ __typename # " + largeComment + "\\n}\"}",
                """{"query":"{ b }"}"""
            ],
            capturedBodies);
    }

    private sealed class CaptureHandler(List<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"data":{"__typename":"Query"}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
