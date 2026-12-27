using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Clients.AliasBatching;
using HotChocolate.Fusion.Transport.Http;
using HotChocolate.Fusion.Types;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace HotChocolate.Fusion.Execution.Clients;

internal sealed class HttpSourceSchemaClientFactory
    : SourceSchemaClientFactory<HttpSourceSchemaClientConfiguration>
    , ISharedSourceSchemaClientFactory
    , IDisposable
{
    private static readonly TimeSpan s_maxClientAge = TimeSpan.FromMinutes(2);
    private static readonly long s_directTransportPauseTicks = 60 * 60 * Stopwatch.Frequency;
    private readonly Lock _sync = new();
    private readonly ConditionalWeakTable<HttpSourceSchemaClientConfiguration, SharedClientEntry> _sharedClients = [];
    private readonly ConditionalWeakTable<HttpSourceSchemaClientConfiguration, AliasBatchQueryCache> _aliasBatchQueryCaches = [];
    private readonly ConditionalWeakTable<
        SocketsHttpHandler,
        ConcurrentDictionary<DirectHttp11PoolKey, DirectHttp11Pool>> _directPools = [];
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<HttpClientFactoryOptions>? _httpClientFactoryOptions;
    private readonly IDisposable? _optionsChangeRegistration;
    private readonly bool _isDefaultHttpClientFactory;

    public HttpSourceSchemaClientFactory(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<HttpClientFactoryOptions>? httpClientFactoryOptions)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = httpClientFactory;
        _httpClientFactoryOptions = httpClientFactoryOptions;
        _isDefaultHttpClientFactory =
            httpClientFactory.GetType().FullName == "Microsoft.Extensions.Http.DefaultHttpClientFactory";
        _optionsChangeRegistration = httpClientFactoryOptions?.OnChange((_, _) => InvalidateSharedClients());
    }

    protected override ISourceSchemaClient CreateClient(
        FusionSchemaDefinition schema,
        HttpSourceSchemaClientConfiguration configuration)
    {
        var httpClient = _httpClientFactory.CreateClient(configuration.HttpClientName);
        httpClient.BaseAddress = configuration.BaseAddress;

        return new HttpSourceSchemaClient(
            GraphQLHttpClient.Create(httpClient, disposeHttpClient: true),
            configuration,
            schema.GetRequestOptions().AnnotateOperationKind,
            GetAliasBatchQueryCache(configuration));
    }

    /// <summary>
    /// Gets the cache that the clients of <paramref name="configuration"/> share, or
    /// <see langword="null"/> when its clients never send alias-batched requests.
    /// </summary>
    internal AliasBatchQueryCache? GetAliasBatchQueryCache(HttpSourceSchemaClientConfiguration configuration)
    {
        var capabilities = configuration.Capabilities;

        // Variable batching and request batching take precedence over alias batching,
        // so a source schema that supports both never receives an alias-batched request.
        if (!capabilities.HasFlag(SourceSchemaClientCapabilities.AliasBatching)
            || (capabilities.HasFlag(SourceSchemaClientCapabilities.VariableBatching)
                && capabilities.HasFlag(SourceSchemaClientCapabilities.RequestBatching)))
        {
            return null;
        }

        return _aliasBatchQueryCaches.GetValue(configuration, static _ => new AliasBatchQueryCache());
    }

    public bool TryGetSharedClient(
        FusionSchemaDefinition schema,
        ISourceSchemaClientConfiguration configuration,
        [NotNullWhen(true)] out SharedSourceSchemaClient? client)
        => TryGetSharedClient(schema, configuration, Stopwatch.GetTimestamp(), out client);

    /// <summary>
    /// Gets the client that serves a request which starts at the given <see cref="Stopwatch"/>
    /// timestamp.
    /// </summary>
    internal bool TryGetSharedClient(
        FusionSchemaDefinition schema,
        ISourceSchemaClientConfiguration configuration,
        long now,
        [NotNullWhen(true)] out SharedSourceSchemaClient? client)
    {
        // Only clients of the default IHttpClientFactory are shared.
        if (!_isDefaultHttpClientFactory
            || _httpClientFactoryOptions is null
            || configuration is not HttpSourceSchemaClientConfiguration httpConfiguration)
        {
            client = null;
            return false;
        }

        var annotateOperationKind = schema.GetRequestOptions().AnnotateOperationKind;

        if (!_sharedClients.TryGetValue(httpConfiguration, out var entry)
            || !entry.CanServe(annotateOperationKind, now))
        {
            lock (_sync)
            {
                if (!_sharedClients.TryGetValue(httpConfiguration, out entry)
                    || !entry.CanServe(annotateOperationKind, now))
                {
                    entry = CreateSharedClientEntry(
                        schema,
                        httpConfiguration,
                        annotateOperationKind,
                        now,
                        GetDirectTransportStart(entry, now));
                    _sharedClients.AddOrUpdate(httpConfiguration, entry);
                }
            }
        }

        client = entry.Client;
        return client is not null;
    }

    /// <summary>
    /// Gets the timestamp from which on the client that follows <paramref name="previous"/> can use
    /// the direct transport.
    /// </summary>
    private static long GetDirectTransportStart(SharedClientEntry? previous, long now)
        => previous?.Client?.Client is HttpSourceSchemaClient { HasReceivedNonPlainAnswer: true }
            ? now + s_directTransportPauseTicks
            : previous?.DirectTransportStart ?? 0;

    private SharedClientEntry CreateSharedClientEntry(
        FusionSchemaDefinition schema,
        HttpSourceSchemaClientConfiguration configuration,
        bool annotateOperationKind,
        long now,
        long directTransportStart)
    {
        var maxAge = GetMaxClientAge(configuration);

        if (maxAge == TimeSpan.Zero)
        {
            return new SharedClientEntry(null, annotateOperationKind, directTransportStart);
        }

        // The client this one replaces is never disposed, because requests that took it before it
        // expired may still be sending with it, and disposing it would cancel them. Its handler
        // belongs to the IHttpClientFactory, so the garbage collector reclaims the replaced client.
        var canUseDirectTransport = now >= directTransportStart;
        var client = CreateSharedClient(schema, configuration, canUseDirectTransport);
        var expiresAt = now + (long)(maxAge.TotalSeconds * Stopwatch.Frequency);

        return new SharedClientEntry(
            new SharedSourceSchemaClient(client, expiresAt),
            annotateOperationKind,
            directTransportStart);
    }

    private ISourceSchemaClient CreateSharedClient(
        FusionSchemaDefinition schema,
        HttpSourceSchemaClientConfiguration configuration,
        bool canUseDirectTransport)
    {
        if (_httpClientFactory is not IHttpMessageHandlerFactory handlerFactory)
        {
            return CreateClient(schema, configuration);
        }

        // A shared client has no HttpClient configuration callbacks, so this is the client that the
        // IHttpClientFactory creates.
        var handler = handlerFactory.CreateHandler(configuration.HttpClientName);
        var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = configuration.BaseAddress };
        var directClient = canUseDirectTransport
            ? DirectHttp11Client.TryCreate(
                handler,
                configuration.BaseAddress,
                configuration.DefaultAcceptHeaderValue,
                configuration.BatchingAcceptHeaderValue,
                GetOrCreateDirectPool)
            : null;

        return new HttpSourceSchemaClient(
            new DefaultGraphQLHttpClient(httpClient, handler),
            configuration,
            schema.GetRequestOptions().AnnotateOperationKind,
            GetAliasBatchQueryCache(configuration),
            directClient);
    }

    // The pools are never disposed, because requests may still use them. They become unreachable
    // together with their handler, and the garbage collector then closes their connections.
    private DirectHttp11Pool GetOrCreateDirectPool(
        SocketsHttpHandler handler,
        DirectHttp11PoolKey key)
        => _directPools
            .GetValue(handler, static _ => new())
            .GetOrAdd(key, static k => new DirectHttp11Pool(k));

    private void InvalidateSharedClients()
    {
        // Named HttpClient options decide whether and how long clients are shared.
        lock (_sync)
        {
            IEnumerable<KeyValuePair<HttpSourceSchemaClientConfiguration, SharedClientEntry>> entries = _sharedClients;

            foreach (var (_, entry) in entries)
            {
                entry.Client?.Invalidate();
            }

            _sharedClients.Clear();
        }
    }

    internal TimeSpan GetMaxClientAge(HttpSourceSchemaClientConfiguration configuration)
    {
        var options = _httpClientFactoryOptions!.Get(configuration.HttpClientName);

        // Clients with HttpClient configuration callbacks are created per request.
        if (options.HttpClientActions.Count > 0)
        {
            return TimeSpan.Zero;
        }

        var handlerLifetime = options.HandlerLifetime;

        // A shared client is replaced after the handler lifetime, at most after 2 minutes.
        if (handlerLifetime == Timeout.InfiniteTimeSpan || handlerLifetime > s_maxClientAge)
        {
            return s_maxClientAge;
        }

        return handlerLifetime;
    }

    public void Dispose() => _optionsChangeRegistration?.Dispose();

    private sealed record SharedClientEntry(
        SharedSourceSchemaClient? Client,
        bool AnnotateOperationKind,
        long DirectTransportStart)
    {
        public bool CanServe(bool annotateOperationKind, long now)
            => AnnotateOperationKind == annotateOperationKind && (Client is null || Client.IsValid(now));
    }
}
