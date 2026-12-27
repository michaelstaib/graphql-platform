using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using static HotChocolate.Language.Properties.LangWebResources;

namespace HotChocolate.Language;

public ref struct Utf8GraphQLRequestParser
{
    private const string PersistedQuery = "persistedQuery";
    private static readonly JsonReaderOptions s_jsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// The options for a reader that starts at the variables, one level below the request.
    /// </summary>
    private static readonly JsonReaderOptions s_variablesJsonOptions =
        s_jsonOptions with { MaxDepth = 63 };

    private static readonly ArrayPool<GraphQLRequest> s_requestPool = ArrayPool<GraphQLRequest>.Shared;
    private static readonly ArrayPool<byte> s_bytePool = ArrayPool<byte>.Shared;

    private readonly IDocumentHashProvider? _hashProvider;
    private readonly IDocumentCache? _cache;
    private readonly bool _useCache;
    private readonly ParserOptions? _options;
    private readonly bool _skipDocumentBody;
    private readonly DocumentHashCache? _hashCache;

    public Utf8GraphQLRequestParser(
        ParserOptions? options = null,
        IDocumentCache? cache = null,
        IDocumentHashProvider? hashProvider = null,
        bool skipDocumentBody = false)
    {
        _options = options ?? ParserOptions.Default;
        _cache = cache;
        _hashProvider = hashProvider;
        _useCache = cache is not null;
        _skipDocumentBody = skipDocumentBody;
    }

    /// <summary>
    /// Initializes a new parser that looks up the hash of a repeated document in
    /// <paramref name="hashCache"/>. The hash cache is ignored when it holds the hashes of
    /// another hash provider or when <paramref name="cache"/> is <c>null</c>.
    /// </summary>
    internal Utf8GraphQLRequestParser(
        ParserOptions? options,
        IDocumentCache? cache,
        IDocumentHashProvider? hashProvider,
        bool skipDocumentBody,
        DocumentHashCache? hashCache)
        : this(options, cache, hashProvider, skipDocumentBody)
    {
        if (cache is not null
            && hashCache is not null
            && ReferenceEquals(hashCache.HashProvider, hashProvider))
        {
            _hashCache = hashCache;
        }
    }

    public readonly GraphQLRequest[] Parse(ReadOnlySpan<byte> requestData)
    {
        if (_useCache
            && _hashCache is not null
            && !_skipDocumentBody
            && TryParseCachedSingleRequest(requestData, out var request))
        {
            return [request];
        }

        var reader = new Utf8JsonReader(requestData, s_jsonOptions);
        return Parse(ref reader);
    }

    public readonly GraphQLRequest[] Parse(ReadOnlySequence<byte> requestData)
    {
        if (requestData.IsSingleSegment)
        {
#if NET8_0_OR_GREATER
            return Parse(requestData.FirstSpan);
#else
            return Parse(requestData.First.Span);
#endif
        }

        var reader = new Utf8JsonReader(requestData, s_jsonOptions);
        return Parse(ref reader);
    }

    private readonly bool TryParseCachedSingleRequest(
        ReadOnlySpan<byte> requestData,
        [NotNullWhen(true)] out GraphQLRequest? request)
    {
        request = null;

        var pos = SkipJsonWhitespace(requestData, 0);

        if (pos >= requestData.Length || requestData[pos] != (byte)'{')
        {
            return false;
        }

        pos = SkipJsonWhitespace(requestData, pos + 1);

        if (pos >= requestData.Length || requestData[pos] == (byte)'}')
        {
            return false;
        }

        var hashCache = _hashCache!;
        var hasQuery = false;
        var isDocumentEscaped = false;
        ReadOnlySpan<byte> rawQuery = default;
        OperationDocumentHash knownHash = default;
        string? operationName = null;
        JsonDocument? variables = null;
        var succeeded = false;

        try
        {
            while (true)
            {
                if (pos >= requestData.Length || requestData[pos] != (byte)'"')
                {
                    return false;
                }

                pos++;
                var keyStart = pos;
                var keyEndOffset = requestData.Slice(pos).IndexOf((byte)'"');

                if (keyEndOffset <= 0)
                {
                    return false;
                }

                var key = requestData.Slice(keyStart, keyEndOffset);
                pos = SkipJsonWhitespace(requestData, keyStart + keyEndOffset + 1);

                if (pos >= requestData.Length || requestData[pos] != (byte)':')
                {
                    return false;
                }

                pos = SkipJsonWhitespace(requestData, pos + 1);

                if (pos >= requestData.Length)
                {
                    return false;
                }

                if (key.SequenceEqual("query"u8))
                {
                    if (hasQuery || requestData[pos] != (byte)'"')
                    {
                        return false;
                    }

                    var queryStart = pos + 1;
                    var quotePos = FindJsonStringEnd(requestData, queryStart, out isDocumentEscaped);

                    if (quotePos <= queryStart)
                    {
                        return false;
                    }

                    rawQuery = requestData.Slice(queryStart, quotePos - queryStart);

                    if (rawQuery.Length > hashCache.MaxDocumentLength
                        || !hashCache.TryGetHash(rawQuery, isDocumentEscaped, out knownHash)
                        || knownHash.IsEmpty)
                    {
                        return false;
                    }

                    pos = quotePos + 1;
                    hasQuery = true;
                }
                else if (key.SequenceEqual("operationName"u8))
                {
                    if (requestData[pos] == (byte)'"')
                    {
                        pos++;
                        var nameStart = pos;
                        var nameEndOffset = requestData.Slice(pos).IndexOf((byte)'"');

                        if (nameEndOffset < 0)
                        {
                            return false;
                        }

                        var nameSpan = requestData.Slice(nameStart, nameEndOffset);

                        if (!IsPlainAsciiUnescaped(nameSpan))
                        {
                            return false;
                        }

                        if (nameSpan.Length > 0)
                        {
                            operationName = DecodeAscii(nameSpan);
                        }

                        pos = nameStart + nameEndOffset + 1;
                    }
                    else if (TryConsumeNull(requestData, ref pos))
                    {
                        // Null is acceptable, leave operationName unchanged.
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (key.SequenceEqual("variables"u8))
                {
                    var next = requestData[pos];

                    if (next is (byte)'{' or (byte)'[')
                    {
                        var valueReader = new Utf8JsonReader(requestData.Slice(pos), s_variablesJsonOptions);

                        try
                        {
                            if (!valueReader.Read())
                            {
                                return false;
                            }

                            var parsed = JsonDocument.ParseValue(ref valueReader);
                            variables?.Dispose();
                            variables = parsed;
                            pos += (int)valueReader.BytesConsumed;
                        }
                        catch (JsonException)
                        {
                            return false;
                        }
                    }
                    else if (TryConsumeNull(requestData, ref pos))
                    {
                        // Null is acceptable, leave variables unchanged.
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }

                pos = SkipJsonWhitespace(requestData, pos);

                if (pos >= requestData.Length)
                {
                    return false;
                }

                var delimiter = requestData[pos];

                if (delimiter == (byte)',')
                {
                    pos = SkipJsonWhitespace(requestData, pos + 1);
                    continue;
                }

                if (delimiter == (byte)'}')
                {
                    pos = SkipJsonWhitespace(requestData, pos + 1);
                    break;
                }

                return false;
            }

            if (!hasQuery || pos != requestData.Length)
            {
                return false;
            }

            DocumentNode document;

            if (_cache!.TryGetDocument(knownHash.Value, out var cachedDocument))
            {
                document = cachedDocument.Body;
            }
            else
            {
                document = ParseUnescapedDocument(rawQuery, isDocumentEscaped);
            }

            request = new GraphQLRequest(
                document,
                new OperationDocumentId(knownHash.Value),
                knownHash,
                operationName,
                errorHandlingMode: null,
                variables,
                extensions: null,
                hasDocumentBody: false);
            succeeded = true;
            return true;
        }
        finally
        {
            if (!succeeded)
            {
                variables?.Dispose();
            }
        }
    }

    private readonly DocumentNode ParseUnescapedDocument(ReadOnlySpan<byte> rawQuery, bool isEscaped)
    {
        var options = _options ?? ParserOptions.Default;

        if (!isEscaped)
        {
            return Utf8GraphQLParser.Parse(rawQuery, options);
        }

        var rentedBuffer = s_bytePool.Rent(rawQuery.Length);

        try
        {
            var documentBody = rentedBuffer.AsSpan(0, Unescape(rawQuery, rentedBuffer));
            return Utf8GraphQLParser.Parse(documentBody, options);
        }
        finally
        {
            s_bytePool.Return(rentedBuffer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipJsonWhitespace(ReadOnlySpan<byte> data, int pos)
    {
        while ((uint)pos < (uint)data.Length)
        {
            var b = data[pos];

            if (b > (byte)' ')
            {
                break;
            }

            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                break;
            }

            pos++;
        }

        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeNull(ReadOnlySpan<byte> data, ref int pos)
    {
        if (data.Length - pos >= 4 && data.Slice(pos, 4).SequenceEqual("null"u8))
        {
            pos += 4;
            return true;
        }

        return false;
    }

    private static int FindJsonStringEnd(
        ReadOnlySpan<byte> data,
        int start,
        out bool isEscaped)
    {
        var searchPos = start;
        var sawEscapedQuote = false;

        while (true)
        {
            var offset = data.Slice(searchPos).IndexOf((byte)'"');

            if (offset < 0)
            {
                isEscaped = false;
                return -1;
            }

            var quotePos = searchPos + offset;

            if (quotePos > start && data[quotePos - 1] == (byte)'\\')
            {
                var backslashes = 1;
                var checkPos = quotePos - 2;

                while (checkPos >= start && data[checkPos] == (byte)'\\')
                {
                    backslashes++;
                    checkPos--;
                }

                if ((backslashes & 1) != 0)
                {
                    sawEscapedQuote = true;
                    searchPos = quotePos + 1;
                    continue;
                }
            }

            isEscaped = sawEscapedQuote
                || data.Slice(start, quotePos - start).IndexOf((byte)'\\') >= 0;
            return quotePos;
        }
    }

    private static string DecodeAscii(ReadOnlySpan<byte> data)
    {
#if NET8_0_OR_GREATER
        return Encoding.ASCII.GetString(data);
#else
        unsafe
        {
            fixed (byte* ptr = data)
            {
                return Encoding.ASCII.GetString(ptr, data.Length);
            }
        }
#endif
    }

    private static bool IsPlainAsciiUnescaped(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];

            if (b < 0x20 || b >= 0x7F || b == (byte)'\\')
            {
                return false;
            }
        }

        return true;
    }

    private readonly GraphQLRequest[] Parse(ref Utf8JsonReader reader)
    {
        try
        {
            if (!reader.Read())
            {
                throw new InvalidGraphQLRequestException(
                    Utf8GraphQLRequestParser_Parse_EmptyJSONDocument,
                    new JsonException(Utf8GraphQLRequestParser_Parse_EmptyJSONDocument));
            }

            return reader.TokenType switch
            {
                JsonTokenType.StartObject => [ParseRequest(ref reader, OperationDocumentId.Empty)],
                JsonTokenType.StartArray => ParseBatchRequest(ref reader),
                _ => throw new InvalidGraphQLRequestException(Utf8GraphQLRequestParser_Parse_InvalidRequestStructure)
            };
        }
        catch (JsonException ex)
        {
            throw new InvalidGraphQLRequestException(
                Utf8GraphQLRequestParser_Parse_InvalidJSONDocument_,
                ex);
        }
    }

    public readonly GraphQLRequest ParsePersistedOperation(
        OperationDocumentId operationId,
        string? operationName,
        ReadOnlySpan<byte> requestData)
    {
        var reader = new Utf8JsonReader(requestData, s_jsonOptions);
        return ParsePersistedOperation(operationId, operationName, ref reader);
    }

    public readonly GraphQLRequest ParsePersistedOperation(
        OperationDocumentId operationId,
        string? operationName,
        ReadOnlySequence<byte> requestData)
    {
        var reader = new Utf8JsonReader(requestData, s_jsonOptions);
        return ParsePersistedOperation(operationId, operationName, ref reader);
    }

    private readonly GraphQLRequest ParsePersistedOperation(
        OperationDocumentId operationId,
        string? operationName,
        ref Utf8JsonReader reader)
    {
        try
        {
            if (!reader.Read())
            {
                throw new InvalidGraphQLRequestException(
                    Utf8GraphQLRequestParser_Parse_EmptyJSONDocument,
                    new JsonException(Utf8GraphQLRequestParser_Parse_EmptyJSONDocument));
            }

            var request = ParseRequest(ref reader, operationId);

            try
            {
                return new GraphQLRequest(
                    request.Document,
                    operationId,
                    request.DocumentHash,
                    operationName,
                    request.ErrorHandlingMode,
                    request.Variables,
                    request.Extensions);
            }
            catch
            {
                request.Dispose();
                throw;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidGraphQLRequestException(
                Utf8GraphQLRequestParser_Parse_InvalidJSONDocument_,
                ex);
        }
    }

    private readonly GraphQLRequest[] ParseBatchRequest(ref Utf8JsonReader reader)
    {
        const int initialCapacity = 16;
        var rentedArray = s_requestPool.Rent(initialCapacity);
        var count = 0;
        var remainingBatchNodes = (_options ?? ParserOptions.Default).MaxAllowedNodesPerBatch;

        try
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    // Expand array if needed
                    if (count == rentedArray.Length)
                    {
                        var newArray = s_requestPool.Rent(rentedArray.Length * 2);
                        Array.Copy(rentedArray, newArray, count);
                        s_requestPool.Return(rentedArray, clearArray: true);
                        rentedArray = newArray;
                    }

                    rentedArray[count] = ParseRequest(
                        ref reader,
                        OperationDocumentId.Empty,
                        ref remainingBatchNodes);
                    count++;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var result = new GraphQLRequest[count];
            Array.Copy(rentedArray, result, count);
            return result;
        }
        catch
        {
            for (var i = 0; i < count; i++)
            {
                rentedArray[i].Dispose();
            }

            throw;
        }
        finally
        {
            s_requestPool.Return(rentedArray, clearArray: true);
        }
    }

    private readonly GraphQLRequest ParseRequest(ref Utf8JsonReader reader, OperationDocumentId documentId = default)
    {
        var remainingBatchNodes = int.MaxValue;
        return ParseRequest(ref reader, documentId, ref remainingBatchNodes);
    }

    private readonly GraphQLRequest ParseRequest(
        ref Utf8JsonReader reader,
        OperationDocumentId documentId,
        ref int remainingBatchNodes)
    {
        DocumentNode? document = null;
        OperationDocumentHash documentHash = default;
        string? operationName = null;
        ErrorHandlingMode? errorHandlingMode = null;
        JsonDocument? variables = null;
        JsonDocument? extensions = null;
        ReadOnlySequence<byte> documentSequence = default;
        ReadOnlySpan<byte> documentSpan = default;
        var isDocumentEscaped = false;
        var hasDocumentBody = false;

        try
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType is not JsonTokenType.PropertyName)
                {
                    throw new InvalidGraphQLRequestException(
                        $"Unexpected token type '{reader.TokenType}'. Expected PropertyName.");
                }

                if (reader.ValueTextEquals("query"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (_skipDocumentBody)
                        {
                            hasDocumentBody = true;
                        }
                        else
                        {
                            isDocumentEscaped = reader.ValueIsEscaped;

                            if (reader.HasValueSequence)
                            {
                                documentSequence = reader.ValueSequence;
                            }
                            else
                            {
                                documentSpan = reader.ValueSpan;
                            }
                        }
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidQueryValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("id"u8) || reader.ValueTextEquals("documentId"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var id = reader.GetString();
                        if (!string.IsNullOrEmpty(id)
                            && !OperationDocumentId.TryParse(id, out documentId))
                        {
                            throw ThrowHelper.InvalidDocumentIdFormat();
                        }
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidDocumentIdValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("operationName"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var name = reader.GetString();
                        if (!string.IsNullOrEmpty(name))
                        {
                            operationName = name;
                        }
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidOperationNameValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("onError"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var mode = reader.GetString();
                        errorHandlingMode = mode?.ToUpperInvariant() switch
                        {
                            "PROPAGATE" => ErrorHandlingMode.Propagate,
                            "NULL" => ErrorHandlingMode.Null,
                            _ => throw ThrowHelper.UnknownOnErrorValue(mode)
                        };
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidOnErrorValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("variables"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        var value = JsonDocument.ParseValue(ref reader);
                        variables?.Dispose();
                        variables = value;
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidVariablesValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("extensions"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        var value = JsonDocument.ParseValue(ref reader);
                        extensions?.Dispose();
                        extensions = value;
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidExtensionsValue(reader.TokenType);
                    }
                }
                else if (reader.ValueTextEquals("operationType"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        // A String is acceptable, just skip it
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Null is acceptable, just skip it
                    }
                    else
                    {
                        throw ThrowHelper.InvalidOperationTypeValue(reader.TokenType);
                    }
                }
                else
                {
                    // The GraphQL over HTTP specification requires a server to ignore request
                    // properties it does not understand, so the whole value is skipped.
                    reader.Read();
                    reader.Skip();
                }
            }

            // Handle persisted queries via extensions
            if (documentSpan.IsEmpty
                && documentSequence.IsEmpty
                && documentId.IsEmpty
                && _useCache
                && extensions is not null
                && TryExtractHash(extensions, out var hash))
            {
                documentId = new OperationDocumentId(hash);
                documentHash = new OperationDocumentHash(
                    hash,
                    _hashProvider!.AlgorithmName,
                    _hashProvider.Format);
            }

            // Parse the GraphQL document if provided
            if (!documentSpan.IsEmpty)
            {
                ParseDocument(
                    documentSpan,
                    isDocumentEscaped,
                    ref document,
                    ref documentHash,
                    ref documentId,
                    ref remainingBatchNodes);
            }
            else if (!documentSequence.IsEmpty)
            {
                ParseDocument(
                    documentSequence,
                    isDocumentEscaped,
                    ref document,
                    ref documentHash,
                    ref documentId,
                    ref remainingBatchNodes);
            }

            // Validation
            if (document is null && documentId.IsEmpty && !hasDocumentBody)
            {
                throw new InvalidGraphQLRequestException(
                    "Request must contain either a query or a document ID.");
            }

            return new GraphQLRequest(
                document,
                documentId.IsEmpty ? null : documentId,
                documentHash.IsEmpty ? null : documentHash,
                operationName,
                errorHandlingMode,
                variables,
                extensions,
                hasDocumentBody);
        }
        catch
        {
            variables?.Dispose();
            extensions?.Dispose();
            throw;
        }
    }

    private readonly void ParseDocument(
        ReadOnlySpan<byte> documentBody,
        bool isEscaped,
        ref DocumentNode? document,
        ref OperationDocumentHash documentHash,
        ref OperationDocumentId documentId,
        ref int remainingBatchNodes)
    {
        byte[]? rentedBuffer = null;

        try
        {
            var rawDocumentBody = documentBody;
            var rememberHash = false;
            OperationDocumentHash knownHash = default;

            // The hash of a repeated document is known from its JSON-encoded bytes,
            // so the document is neither unescaped nor hashed again to look it up.
            if (_hashCache is { } hashCache
                && rawDocumentBody.Length > 0
                && rawDocumentBody.Length <= hashCache.MaxDocumentLength)
            {
                rememberHash = !hashCache.TryGetHash(rawDocumentBody, isEscaped, out knownHash);
            }

            var isHashKnown = !knownHash.IsEmpty;

            if (isEscaped && !isHashKnown)
            {
                rentedBuffer = s_bytePool.Rent(documentBody.Length);
                documentBody = rentedBuffer.AsSpan(0, Unescape(documentBody, rentedBuffer));
            }

            // Now use the document bytes for parsing and caching
            if (_useCache)
            {
                if (documentId.HasValue && _cache!.TryGetDocument(documentId.Value, out var cachedDocument))
                {
                    document = cachedDocument.Body;
                    documentHash = cachedDocument.Hash;
                }
                else if (isHashKnown || documentBody.Length > 0)
                {
                    var hash = isHashKnown ? knownHash : _hashProvider!.ComputeHash(documentBody);
                    documentHash = hash;

                    if (_cache!.TryGetDocument(hash.Value, out cachedDocument))
                    {
                        document = cachedDocument.Body;

                        if (rememberHash)
                        {
                            _hashCache!.Add(rawDocumentBody, isEscaped, hash);
                        }
                    }
                    else
                    {
                        if (isEscaped && isHashKnown)
                        {
                            rentedBuffer = s_bytePool.Rent(documentBody.Length);
                            documentBody = rentedBuffer.AsSpan(0, Unescape(documentBody, rentedBuffer));
                        }

                        document = Utf8GraphQLParser.Parse(
                            documentBody,
                            _options,
                            ref remainingBatchNodes);
                    }

                    if (documentId.IsEmpty)
                    {
                        documentId = new OperationDocumentId(hash.Value);
                    }
                }
            }
            else
            {
                document = Utf8GraphQLParser.Parse(documentBody, _options, ref remainingBatchNodes);
            }
        }
        finally
        {
            if (rentedBuffer != null)
            {
                s_bytePool.Return(rentedBuffer);
            }
        }
    }

    private static int Unescape(ReadOnlySpan<byte> documentBody, byte[] buffer)
    {
        Span<byte> unescapedDocumentBody = buffer;
        Utf8Helper.Unescape(documentBody, ref unescapedDocumentBody, isBlockString: false);
        return unescapedDocumentBody.Length;
    }

    private readonly void ParseDocument(
        ReadOnlySequence<byte> documentBody,
        bool isEscaped,
        ref DocumentNode? document,
        ref OperationDocumentHash documentHash,
        ref OperationDocumentId documentId,
        ref int remainingBatchNodes)
    {
        // When we need to unescape, escape sequences can span segment boundaries,
        // so we must work with contiguous memory. Delegate to the span-based overload
        // which already handles unescaping.
        if (isEscaped)
        {
            var length = checked((int)documentBody.Length);
            var rented = s_bytePool.Rent(length);

            try
            {
                documentBody.CopyTo(rented);
                ParseDocument(
                    rented.AsSpan(0, length),
                    isEscaped,
                    ref document,
                    ref documentHash,
                    ref documentId,
                    ref remainingBatchNodes);
            }
            finally
            {
                s_bytePool.Return(rented);
            }

            return;
        }

        if (_useCache)
        {
            if (documentId.HasValue && _cache!.TryGetDocument(documentId.Value, out var cachedDocument))
            {
                document = cachedDocument.Body;
                documentHash = cachedDocument.Hash;
            }
            else if (documentBody.Length > 0)
            {
                var hash = _hashProvider!.ComputeHash(documentBody);
                documentHash = hash;

                document = _cache!.TryGetDocument(hash.Value, out cachedDocument)
                    ? cachedDocument.Body
                    : Utf8GraphQLParser.Parse(documentBody, _options, ref remainingBatchNodes);

                if (documentId.IsEmpty)
                {
                    documentId = new OperationDocumentId(hash.Value);
                }
            }
        }
        else
        {
            document = Utf8GraphQLParser.Parse(documentBody, _options, ref remainingBatchNodes);
        }
    }

    private readonly bool TryExtractHash(JsonDocument? extensions, out string hash)
        => TryExtractHashInternal(extensions, _hashProvider, out hash);

    public static bool TryExtractHash(
        JsonDocument? extensions,
        IDocumentHashProvider documentHashProvider,
        out string hash)
    {
#if NET10_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(documentHashProvider);
#else
        if (documentHashProvider is null)
        {
            throw new ArgumentNullException(nameof(documentHashProvider));
        }
#endif

        return TryExtractHashInternal(extensions, documentHashProvider, out hash);
    }

    private static bool TryExtractHashInternal(
        JsonDocument? extensions,
        IDocumentHashProvider? documentHashProvider,
        out string hash)
    {
        if (extensions is not null
            && extensions.RootElement.TryGetProperty(PersistedQuery, out var persistedQuery)
            && persistedQuery.ValueKind == JsonValueKind.Object
            && documentHashProvider is not null
            && persistedQuery.TryGetProperty(documentHashProvider.Name, out var hashElement)
            && hashElement.ValueKind == JsonValueKind.String)
        {
            hash = hashElement.GetString()!;
            return true;
        }

        hash = string.Empty;
        return false;
    }

    public static GraphQLRequest[] Parse(
        ReadOnlySpan<byte> requestData,
        ParserOptions? options = null,
        IDocumentCache? cache = null,
        IDocumentHashProvider? hashProvider = null)
        => new Utf8GraphQLRequestParser(options, cache, hashProvider).Parse(requestData);

    public static GraphQLRequest[] Parse(
        ReadOnlySequence<byte> requestData,
        ParserOptions? options = null,
        IDocumentCache? cache = null,
        IDocumentHashProvider? hashProvider = null)
        => new Utf8GraphQLRequestParser(options, cache, hashProvider).Parse(requestData);
}
