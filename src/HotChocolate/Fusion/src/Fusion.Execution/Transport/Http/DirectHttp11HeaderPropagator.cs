#if NET10_0_OR_GREATER
using System.Collections;
using System.Runtime.CompilerServices;
#endif
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace HotChocolate.Fusion.Transport.Http;

/// <summary>
/// Reads outbound propagated headers from an ASP.NET Core header propagation handler so they can
/// be written directly into an HTTP/1.1 request buffer.
/// </summary>
internal sealed class DirectHttp11HeaderPropagator
{
    internal const string HandlerTypeName =
        "Microsoft.AspNetCore.HeaderPropagation.HeaderPropagationMessageHandler";

#if NET10_0_OR_GREATER
    private const string ProbeValue = "__hc_hp";
    private const int MaxLookups = 32;

    private readonly object _values;
    private readonly Entry[] _entries;

    private DirectHttp11HeaderPropagator(object values, Entry[] entries)
    {
        _values = values;
        _entries = entries;
    }
#endif

    public static bool TryCreate(
        DelegatingHandler handler,
        [NotNullWhen(true)] out DirectHttp11HeaderPropagator? propagator)
    {
#if NET10_0_OR_GREATER
        propagator = null;

        try
        {
            var values = Accessors.CreateValues();
            // No lookup of this probe has a value, so the handler asks for every entry.
            var lookupCount = Probe(handler, values, index: -1).LookupCount;

            if (lookupCount > MaxLookups)
            {
                return false;
            }

            var entries = new List<Entry>(lookupCount);

            for (var i = 0; i < lookupCount; i++)
            {
                var (_, capturedName, outboundName) = Probe(handler, values, i);

                // The handler sends nothing for an entry whose outbound name is not valid.
                if (capturedName is null || outboundName is null)
                {
                    continue;
                }

                if (IsReservedRequestHeader(outboundName) || !IsValidHeaderName(outboundName))
                {
                    return false;
                }

                entries.Add(
                    new Entry(
                        capturedName,
                        outboundName,
                        Encoding.ASCII.GetBytes($"{outboundName}: ")));
            }

            propagator = new DirectHttp11HeaderPropagator(values, [.. entries]);
            return true;
        }
        catch
        {
            return false;
        }
#else
        propagator = null;
        return false;
#endif
    }

    /// <summary>
    /// Gets the headers captured for the current request. Returns <see langword="false"/> when
    /// header propagation requires falling back to the standard HTTP handler pipeline.
    /// </summary>
    public bool TryGetHeaders(
        [NotNullWhen(true)] out IDictionary<string, StringValues>? headers)
    {
#if NET10_0_OR_GREATER
        headers = Accessors.GetValuesHeaders(_values);
        return headers is not null;
#else
        headers = null;
        return false;
#endif
    }

    /// <summary>
    /// Writes <paramref name="prefix"/> and the propagated ones of <paramref name="headers"/> to
    /// <paramref name="destination"/>. Returns <see langword="false"/> and writes nothing when
    /// header propagation requires falling back to the standard HTTP handler pipeline.
    /// </summary>
    public bool TryWriteTo(
        DirectHttp11SendBuffer destination,
        ReadOnlySpan<byte> prefix,
        IDictionary<string, StringValues> headers)
    {
#if NET10_0_OR_GREATER
        while (true)
        {
            var span = destination.FreeSpan;
            var headersSpan = prefix.Length < span.Length ? span[prefix.Length..] : default;

            if (!TryWrite(headers, headersSpan, out var headersLength))
            {
                return false;
            }

            var length = checked(prefix.Length + headersLength);

            if (length <= span.Length)
            {
                prefix.CopyTo(span);
                destination.Advance(length);
                return true;
            }

            destination.ReserveHeaders(length);
        }
#else
        return false;
#endif
    }

#if NET10_0_OR_GREATER
    /// <summary>
    /// Writes the headers as far as they fit and sets <paramref name="length"/> to the length of
    /// all of them. Returns <see langword="false"/> when they cannot be propagated.
    /// </summary>
    private bool TryWrite(
        IDictionary<string, StringValues> headers,
        Span<byte> destination,
        out int length)
    {
        length = 0;

        if (headers.Count == 0)
        {
            return true;
        }

        var entries = _entries;

        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var entry = ref entries[i];

            // Duplicate entries targeting the same outbound header name are skipped.
            if (!headers.TryGetValue(entry.CapturedName, out var values)
                || StringValues.IsNullOrEmpty(values)
                || HasEarlierMatch(entries, headers, i, entry.OutboundName))
            {
                continue;
            }

            if (values.Count > 1 && HasOwnSeparator(entry.OutboundName))
            {
                return false;
            }

            Append(entry.OutboundPrefix, destination, ref length);

            for (var j = 0; j < values.Count; j++)
            {
                if (j > 0)
                {
                    Append(", "u8, destination, ref length);
                }

                if (!TryAppendValue(values[j], destination, ref length))
                {
                    return false;
                }
            }

            Append("\r\n"u8, destination, ref length);
        }

        return true;
    }

    private static void Append(ReadOnlySpan<byte> value, Span<byte> destination, ref int length)
    {
        if (value.Length <= destination.Length - length)
        {
            value.CopyTo(destination[length..]);
        }

        length = checked(length + value.Length);
    }

    /// <summary>
    /// Appends a header value. Returns <see langword="false"/> when it is <see langword="null"/>
    /// or has a character that is not allowed.
    /// </summary>
    private static bool TryAppendValue(string? value, Span<byte> destination, ref int length)
    {
        if (value is null)
        {
            return false;
        }

        var target = value.Length <= destination.Length - length
            ? destination.Slice(length, value.Length)
            : default;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if ((c < 0x20 && c != '\t') || c >= 0x7F)
            {
                return false;
            }

            if (i < target.Length)
            {
                target[i] = (byte)c;
            }
        }

        length = checked(length + value.Length);
        return true;
    }

    /// <summary>
    /// Sends a canceled request through the handler in which only the lookup at
    /// <paramref name="index"/> has a value. Returns the number of lookups, the captured name of
    /// that lookup, and the name of the header that was added for it.
    /// </summary>
    private static (int LookupCount, string? CapturedName, string? OutboundName) Probe(
        DelegatingHandler handler,
        object values,
        int index)
    {
        var probe = new ProbeHeaderDictionary(index);
        var previousHeaders = Accessors.GetValuesHeaders(values);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:1/")
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.TryAddWithoutValidation("Accept", ContentType.Json);
        request.Content.Headers.TryAddWithoutValidation("Content-Type", ContentType.Json);

        try
        {
            Accessors.SetValuesHeaders(values, probe);
            _ = Accessors.InvokeSendAsync(handler, request, new CancellationToken(canceled: true));
        }
        finally
        {
            Accessors.SetValuesHeaders(values, previousHeaders);
        }

        var outboundName = FindProbeValue(request.Headers)
            ?? FindProbeValue(request.Content.Headers);
        return (probe.LookupCount, probe.CapturedName, outboundName);
    }

    private static string? FindProbeValue(System.Net.Http.Headers.HttpHeaders headers)
    {
        foreach (var (name, value) in headers.NonValidated)
        {
            if (value.ToString() == ProbeValue)
            {
                return name;
            }
        }

        return null;
    }

    private static bool HasEarlierMatch(
        Entry[] entries,
        IDictionary<string, StringValues> headers,
        int currentIndex,
        string outboundName)
    {
        for (var j = 0; j < currentIndex; j++)
        {
            ref readonly var earlier = ref entries[j];

            if (earlier.OutboundName.Equals(outboundName, StringComparison.OrdinalIgnoreCase)
                && headers.TryGetValue(earlier.CapturedName, out var earlierValue)
                && !StringValues.IsNullOrEmpty(earlierValue))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedRequestHeader(string name)
        => name.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Expect", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns whether <see cref="HttpClient"/> joins the values of the header with something else
    /// than a comma.
    /// </summary>
    private static bool HasOwnSeparator(string name)
        => name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
            || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHeaderName(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (c <= 0x20 || c >= 0x7F || c == ':')
            {
                return false;
            }
        }

        return true;
    }
#endif

    private readonly struct Entry(string capturedName, string outboundName, byte[] outboundPrefix)
    {
        public string CapturedName { get; } = capturedName;

        public string OutboundName { get; } = outboundName;

        public byte[] OutboundPrefix { get; } = outboundPrefix;
    }

#if NET10_0_OR_GREATER
    private sealed class ProbeHeaderDictionary(int index) : IDictionary<string, StringValues>
    {
        public int LookupCount { get; private set; }

        public string? CapturedName { get; private set; }

        public bool TryGetValue(string key, out StringValues value)
        {
            if (LookupCount++ != index)
            {
                value = default;
                return false;
            }

            CapturedName = key;
            value = ProbeValue;
            return true;
        }

        public StringValues this[string key]
        {
            get => throw Execution.ThrowHelper.HeaderCaptureNotSupported();
            set => throw Execution.ThrowHelper.HeaderCaptureNotSupported();
        }

        public ICollection<string> Keys => [];

        public ICollection<StringValues> Values => [];

        public int Count => 0;

        public bool IsReadOnly => true;

        public void Add(string key, StringValues value)
            => throw Execution.ThrowHelper.HeaderCaptureNotSupported();

        public void Add(KeyValuePair<string, StringValues> item)
            => throw Execution.ThrowHelper.HeaderCaptureNotSupported();

        public void Clear()
            => throw Execution.ThrowHelper.HeaderCaptureNotSupported();

        public bool Contains(KeyValuePair<string, StringValues> item) => false;

        public bool ContainsKey(string key) => false;

        public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex) { }

        public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator()
            => Enumerable.Empty<KeyValuePair<string, StringValues>>().GetEnumerator();

        public bool Remove(string key) => false;

        public bool Remove(KeyValuePair<string, StringValues> item) => false;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static class Accessors
    {
        private const string ValuesType =
            "Microsoft.AspNetCore.HeaderPropagation.HeaderPropagationValues, Microsoft.AspNetCore.HeaderPropagation";

        [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
        [return: UnsafeAccessorType(ValuesType)]
        public static extern object CreateValues();

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Headers")]
        public static extern IDictionary<string, StringValues>? GetValuesHeaders(
            [UnsafeAccessorType(ValuesType)] object values);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Headers")]
        public static extern void SetValuesHeaders(
            [UnsafeAccessorType(ValuesType)] object values,
            IDictionary<string, StringValues>? headers);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendAsync")]
        public static extern Task<HttpResponseMessage> InvokeSendAsync(
            HttpMessageHandler handler,
            HttpRequestMessage request,
            CancellationToken cancellationToken);
    }
#endif
}
