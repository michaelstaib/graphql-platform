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
    private const string ProbePrefix = "__hc_hp_";
    private const int MaxDiscoveryPasses = 8;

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
        try
        {
            var values = Accessors.CreateValues();
            var entries = new List<Entry>();
            var suppressedCapturedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var pass = 0; pass < MaxDiscoveryPasses; pass++)
            {
                var recording = new RecordingHeaderDictionary(suppressedCapturedNames);
                var previousHeaders = Accessors.GetValuesHeaders(values);

                using var probeRequest = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:1/")
                {
                    Content = new ByteArrayContent([])
                };

                try
                {
                    Accessors.SetValuesHeaders(values, recording);
                    var task = Accessors.InvokeSendAsync(
                        handler,
                        probeRequest,
                        new CancellationToken(canceled: true));
                    _ = task.IsCanceled;
                }
                catch
                {
                    // Inner handler cancellation or validation is expected when probing.
                }
                finally
                {
                    Accessors.SetValuesHeaders(values, previousHeaders);
                }

                var discoveredInPass = 0;

                if (!CollectDiscoveredHeaders(
                    probeRequest.Headers,
                    recording.CapturedNames,
                    suppressedCapturedNames,
                    entries,
                    ref discoveredInPass))
                {
                    propagator = null;
                    return false;
                }

                if (!CollectDiscoveredHeaders(
                    probeRequest.Content.Headers,
                    recording.CapturedNames,
                    suppressedCapturedNames,
                    entries,
                    ref discoveredInPass))
                {
                    propagator = null;
                    return false;
                }

                if (discoveredInPass == 0)
                {
                    propagator = new DirectHttp11HeaderPropagator(values, [.. entries]);
                    return true;
                }
            }

            // More than MaxDiscoveryPasses fallback chains configured; fall back to the handler pipeline.
            propagator = null;
            return false;
        }
        catch
        {
            propagator = null;
            return false;
        }
#else
        propagator = null;
        return false;
#endif
    }

    /// <summary>
    /// Captures the current request's propagated headers and computes their serialized byte length.
    /// Returns <see langword="false"/> when header propagation requires falling back to the
    /// standard HTTP handler pipeline.
    /// </summary>
    public bool TryPrepare(out PreparedHeaders prepared)
    {
#if NET10_0_OR_GREATER
        var headers = Accessors.GetValuesHeaders(_values);

        if (headers is null)
        {
            prepared = default;
            return false;
        }

        if (_entries.Length == 0 || headers.Count == 0)
        {
            prepared = default;
            return true;
        }

        var totalBytes = 0;
        var matchedCount = 0;
        var entries = _entries;

        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var entry = ref entries[i];

            if (!headers.TryGetValue(entry.CapturedName, out var value)
                || StringValues.IsNullOrEmpty(value))
            {
                continue;
            }

            // Skip duplicate entries targeting the same outbound header name.
            if (HasEarlierMatch(entries, headers, i, entry.OutboundName))
            {
                continue;
            }

            if (!TryMeasureValues(value, out var valueBytes))
            {
                prepared = default;
                return false;
            }

            totalBytes += entry.OutboundPrefix.Length + valueBytes + 2;
            matchedCount++;
        }

        prepared = matchedCount == 0
            ? default
            : new PreparedHeaders(entries, headers, totalBytes);
        return true;
#else
        prepared = default;
        return false;
#endif
    }

#if NET10_0_OR_GREATER
    private static bool CollectDiscoveredHeaders(
        System.Net.Http.Headers.HttpHeaders headers,
        List<string> capturedNames,
        HashSet<string> suppressedCapturedNames,
        List<Entry> entries,
        ref int discoveredInPass)
    {
        foreach (var header in headers)
        {
            string? token = null;

            foreach (var v in header.Value)
            {
                token = v;
                break;
            }

            if (token is null
                || !token.StartsWith(ProbePrefix, StringComparison.Ordinal)
                || !int.TryParse(token.AsSpan(ProbePrefix.Length), out var index)
                || (uint)index >= (uint)capturedNames.Count)
            {
                continue;
            }

            var capturedName = capturedNames[index];
            var outboundName = header.Key;

            suppressedCapturedNames.Add(capturedName);
            discoveredInPass++;

            if (IsReservedRequestHeader(outboundName))
            {
                continue;
            }

            if (!IsValidHeaderName(outboundName))
            {
                return false;
            }

            entries.Add(new Entry(capturedName, outboundName, Encoding.ASCII.GetBytes($"{outboundName}: ")));
        }

        return true;
    }
#endif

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

#if NET10_0_OR_GREATER
    private static bool TryMeasureValues(StringValues values, out int byteCount)
    {
        if (values.Count == 1)
        {
            var single = values[0];

            if (single is null || !IsValidAsciiHeaderValue(single))
            {
                byteCount = 0;
                return false;
            }

            byteCount = single.Length;
            return true;
        }

        var total = 0;

        for (var i = 0; i < values.Count; i++)
        {
            var part = values[i];

            if (part is null || !IsValidAsciiHeaderValue(part))
            {
                byteCount = 0;
                return false;
            }

            if (i > 0)
            {
                total += 2;
            }

            total += part.Length;
        }

        byteCount = total;
        return true;
    }

    private static bool IsReservedRequestHeader(string name)
        => name.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Accept", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase);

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

    private static bool IsValidAsciiHeaderValue(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if ((c < 0x20 && c != '\t') || c >= 0x7F)
            {
                return false;
            }
        }

        return true;
    }
#endif

    internal readonly struct PreparedHeaders
    {
        private readonly Entry[]? _entries;
        private readonly IDictionary<string, StringValues>? _headers;

        public PreparedHeaders(
            Entry[] entries,
            IDictionary<string, StringValues> headers,
            int byteCount)
        {
            _entries = entries;
            _headers = headers;
            ByteCount = byteCount;
        }

        public int ByteCount { get; }

        public int WriteTo(Span<byte> destination)
        {
            if (ByteCount == 0 || _entries is null || _headers is null)
            {
                return 0;
            }

            var written = 0;
            var entries = _entries;
            var headers = _headers;

            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];

                if (!headers.TryGetValue(entry.CapturedName, out var value)
                    || StringValues.IsNullOrEmpty(value)
                    || HasEarlierMatch(entries, headers, i, entry.OutboundName))
                {
                    continue;
                }

                entry.OutboundPrefix.CopyTo(destination[written..]);
                written += entry.OutboundPrefix.Length;

                if (value.Count == 1)
                {
                    var single = value[0];
                    written += Encoding.ASCII.GetBytes(single, destination[written..]);
                }
                else
                {
                    for (var j = 0; j < value.Count; j++)
                    {
                        if (j > 0)
                        {
                            destination[written++] = (byte)',';
                            destination[written++] = (byte)' ';
                        }

                        written += Encoding.ASCII.GetBytes(value[j], destination[written..]);
                    }
                }

                destination[written++] = (byte)'\r';
                destination[written++] = (byte)'\n';
            }

            return written;
        }
    }

    internal readonly struct Entry(string capturedName, string outboundName, byte[] outboundPrefix)
    {
        public string CapturedName { get; } = capturedName;

        public string OutboundName { get; } = outboundName;

        public byte[] OutboundPrefix { get; } = outboundPrefix;
    }

#if NET10_0_OR_GREATER
    private sealed class RecordingHeaderDictionary(HashSet<string> suppressed) : IDictionary<string, StringValues>
    {
        public List<string> CapturedNames { get; } = [];

        public bool TryGetValue(string key, out StringValues value)
        {
            if (suppressed.Contains(key))
            {
                value = default;
                return false;
            }

            var index = CapturedNames.Count;
            CapturedNames.Add(key);
            value = $"{ProbePrefix}{index}";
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
