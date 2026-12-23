using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using HotChocolate.AspNetCore.Formatters;
using HotChocolate.AspNetCore.Instrumentation;
using HotChocolate.AspNetCore.Parsers;
using HotChocolate.AspNetCore.Utilities;
using HotChocolate.Buffers;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.PersistedOperations;
using HotChocolate.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.AspNetCore;

public sealed class ExecutorSession
    : IRequestExecutor
    , IHttpRequestInterceptor
    , IErrorHandler
{
    private readonly IRequestExecutor _executor;
    private readonly IErrorHandler _errorHandler;
    private readonly IHttpRequestInterceptor _requestInterceptor;
    private readonly ISocketSessionInterceptor _socketSessionInterceptor;
    private readonly IHttpRequestParser _requestParser;
    private readonly HttpRequestLimits _requestLimits;
    private readonly IHttpResponseFormatter _responseFormatter;
    private readonly IServerDiagnosticEvents _diagnosticEvents;
    private readonly bool _isDefaultRequestInterceptor;
    private readonly bool _skipDocumentBody;
    private readonly IError? _operationNotAllowedError;

    public ExecutorSession(IRequestExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);

        _executor = executor;
        _errorHandler = executor.Schema.Services.GetRequiredService<IErrorHandler>();
        _requestInterceptor = executor.Schema.Services.GetRequiredService<IHttpRequestInterceptor>();
        _isDefaultRequestInterceptor = _requestInterceptor.GetType() == typeof(DefaultHttpRequestInterceptor);
        _socketSessionInterceptor = executor.Schema.Services.GetRequiredService<ISocketSessionInterceptor>();
        _responseFormatter = executor.Schema.Services.GetRequiredService<IHttpResponseFormatter>();
        _requestParser = executor.Schema.Services.GetRequiredService<IHttpRequestParser>();
        _requestLimits = executor.Schema.Services.GetRequiredService<HttpRequestLimits>();
        _diagnosticEvents = executor.Schema.Services.GetRequiredService<IServerDiagnosticEvents>();
        var persistedOps = executor.Schema.Services.GetService<PersistedOperationOptions>();
        _skipDocumentBody = persistedOps is { OnlyAllowPersistedDocuments: true, AllowDocumentBody: false };
        _operationNotAllowedError = persistedOps?.OperationNotAllowedError;
    }

    public ISocketSessionInterceptor SocketSessionInterceptor => _socketSessionInterceptor;

    public IServerDiagnosticEvents DiagnosticEvents => _diagnosticEvents;

    internal bool ReportsUnsupportedMethodOrMediaType
        => _responseFormatter is DefaultHttpResponseFormatter formatter
            && formatter.ReportsUnsupportedMethodOrMediaType;

    internal int MaxRequestSize => _requestLimits.MaxRequestSize;

    public ulong Version => _executor.Version;

    public ISchemaDefinition Schema => _executor.Schema;

    public IFeatureCollection Features => _executor.Features;

    public Task<IExecutionResult> ExecuteAsync(
        IOperationRequest request,
        CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(request, cancellationToken);

    public Task<IResponseStream> ExecuteBatchAsync(
        OperationRequestBatch requestBatch,
        CancellationToken cancellationToken = default)
        => _executor.ExecuteBatchAsync(requestBatch, cancellationToken);

    public IError Handle(IError error)
        => _errorHandler.Handle(error);

    public ValueTask OnCreateAsync(
        HttpContext context,
        OperationRequestBuilder requestBuilder,
        CancellationToken cancellationToken)
        => _requestInterceptor.OnCreateAsync(context, _executor, requestBuilder, cancellationToken);

    public ValueTask OnCreateAsync(
        HttpContext context,
        IRequestExecutor requestExecutor,
        OperationRequestBuilder requestBuilder,
        CancellationToken cancellationToken)
        => _requestInterceptor.OnCreateAsync(context, requestExecutor, requestBuilder, cancellationToken);

    public Task<IExecutionResult> ExecuteSingleAsync(
        HttpContext context,
        GraphQLRequest request,
        RequestFlags flags,
        GraphQLServerOptions options)
    {
        if (_isDefaultRequestInterceptor
            && (request.Variables is null || request.Variables.RootElement.ValueKind is JsonValueKind.Object)
            && (request.Document is not null || !OperationDocumentId.IsNullOrEmpty(request.DocumentId))
            && context.Features.Get<IFileLookup>() is null
            && !context.IncludeOperationPlan()
            && context.TryGetCostSwitch() is null)
        {
            _diagnosticEvents.StartSingleRequest(context, request);

            var user = context.User;
            var userState = new UserState(user);
            var operationRequest = new OperationRequest(
                document: request.Document is not null ? new OperationDocument(request.Document) : null,
                documentId: request.DocumentId,
                documentHash: request.DocumentHash,
                operationName: request.OperationName,
                errorHandlingMode: request.ErrorHandlingMode,
                variableValues: request.Variables is not null ? new JsonDocumentOwner(request.Variables) : null,
                extensions: request.Extensions is not null ? new JsonDocumentOwner(request.Extensions) : null,
                contextData: new DefaultHttpContextData(context, user),
                features: new DefaultHttpRequestFeatures(userState, context, user),
                services: context.RequestServices,
                flags: flags);

            return _executor.ExecuteAsync(operationRequest, context.RequestAborted);
        }

        return ExecuteSingleSlowAsync(context, request, flags, options);
    }

    private async Task<IExecutionResult> ExecuteSingleSlowAsync(
        HttpContext context,
        GraphQLRequest request,
        RequestFlags flags,
        GraphQLServerOptions options)
    {
        _diagnosticEvents.StartSingleRequest(context, request);

        var requestBuilder = OperationRequestBuilder.From(request);
        requestBuilder.SetFlags(flags);
        requestBuilder.SetServices(context.RequestServices);

        await _requestInterceptor
            .OnCreateAsync(context, _executor, requestBuilder, context.RequestAborted)
            .ConfigureAwait(false);

        var operationRequest = requestBuilder.Build();

        if (operationRequest is VariableBatchRequest variableBatch)
        {
            if (!options.Batching.HasFlag(AllowedBatching.VariableBatching))
            {
                _diagnosticEvents.HttpRequestError(
                    context,
                    Handle(ErrorHelper.VariableBatchingDisabled()));
                var error = Handle(ErrorHelper.InvalidRequest());
                return OperationResult.FromError(error);
            }

            var maxBatchSize = options.MaxBatchSize;
            if (maxBatchSize > 0
                && variableBatch.VariableValues.Document.RootElement.GetArrayLength() > maxBatchSize)
            {
                var error = Handle(ErrorHelper.BatchSizeExceeded(maxBatchSize));
                _diagnosticEvents.HttpRequestError(context, error);
                return OperationResult.FromError(error);
            }
        }

        return await _executor
            .ExecuteAsync(operationRequest, context.RequestAborted)
            .ConfigureAwait(false);
    }

    private sealed class DefaultHttpRequestFeatures(
        UserState userState,
        HttpContext httpContext,
        ClaimsPrincipal? user)
        : IFeatureCollection
    {
        public bool IsReadOnly => true;

        public bool IsEmpty => false;

        public int Revision => user is not null ? 3 : 2;

        public object? this[Type key]
        {
            get
            {
                ArgumentNullException.ThrowIfNull(key);

                if (key == typeof(HttpContext))
                {
                    return httpContext;
                }

                if (key == typeof(UserState))
                {
                    return userState;
                }

                if (key == typeof(ClaimsPrincipal))
                {
                    return user;
                }

                return null;
            }
            set => throw Utilities.ThrowHelper.FeatureCollection_ReadOnly();
        }

        public TFeature? Get<TFeature>()
        {
            if (typeof(TFeature) == typeof(HttpContext))
            {
                return (TFeature)(object)httpContext;
            }

            if (typeof(TFeature) == typeof(UserState))
            {
                return (TFeature)(object)userState;
            }

            if (typeof(TFeature) == typeof(ClaimsPrincipal))
            {
                return (TFeature?)(object?)user;
            }

            if (typeof(TFeature).IsValueType && Nullable.GetUnderlyingType(typeof(TFeature)) is null)
            {
                throw Utilities.ThrowHelper.FeatureCollection_ValueTypeNotFound(typeof(TFeature));
            }

            return default;
        }

        public bool TryGet<TFeature>([NotNullWhen(true)] out TFeature? feature)
        {
            if (typeof(TFeature) == typeof(HttpContext))
            {
                feature = (TFeature)(object)httpContext;
                return true;
            }

            if (typeof(TFeature) == typeof(UserState))
            {
                feature = (TFeature)(object)userState;
                return true;
            }

            if (typeof(TFeature) == typeof(ClaimsPrincipal) && user is not null)
            {
                feature = (TFeature)(object)user;
                return true;
            }

            feature = default;
            return false;
        }

        public void Set<TFeature>(TFeature? instance)
            => throw Utilities.ThrowHelper.FeatureCollection_ReadOnly();

        public IEnumerator<KeyValuePair<Type, object>> GetEnumerator()
        {
            yield return new KeyValuePair<Type, object>(typeof(UserState), userState);
            yield return new KeyValuePair<Type, object>(typeof(HttpContext), httpContext);

            if (user is not null)
            {
                yield return new KeyValuePair<Type, object>(typeof(ClaimsPrincipal), user);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class DefaultHttpContextData(
        HttpContext httpContext,
        ClaimsPrincipal? user)
        : IReadOnlyDictionary<string, object?>
    {
        private static readonly string[] s_keys = [nameof(HttpContext), nameof(ClaimsPrincipal)];

        public int Count => 2;

        public IEnumerable<string> Keys => s_keys;

        public IEnumerable<object?> Values
        {
            get
            {
                yield return httpContext;
                yield return user;
            }
        }

        public object? this[string key]
        {
            get
            {
                if (TryGetValue(key, out var value))
                {
                    return value;
                }

                throw Utilities.ThrowHelper.ContextData_KeyNotFound(key);
            }
        }

        public bool ContainsKey(string key)
        {
            ArgumentNullException.ThrowIfNull(key);

            return string.Equals(key, nameof(HttpContext), StringComparison.Ordinal)
                || string.Equals(key, nameof(ClaimsPrincipal), StringComparison.Ordinal);
        }

        public bool TryGetValue(string key, out object? value)
        {
            ArgumentNullException.ThrowIfNull(key);

            if (string.Equals(key, nameof(HttpContext), StringComparison.Ordinal))
            {
                value = httpContext;
                return true;
            }

            if (string.Equals(key, nameof(ClaimsPrincipal), StringComparison.Ordinal))
            {
                value = user;
                return true;
            }

            value = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return new KeyValuePair<string, object?>(nameof(HttpContext), httpContext);
            yield return new KeyValuePair<string, object?>(nameof(ClaimsPrincipal), user);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Obsolete("Use the overload that takes GraphQLServerOptions.")]
    public async Task<IResponseStream> ExecuteOperationBatchAsync(
        HttpContext context,
        GraphQLRequest request,
        RequestFlags flags,
        IReadOnlyList<string> operationNames)
    {
        _diagnosticEvents.StartOperationBatchRequest(context, request, operationNames);

        var requestBatch = new IOperationRequest[operationNames.Count];

        for (var i = 0; i < operationNames.Count; i++)
        {
            var requestBuilder = OperationRequestBuilder.From(request);
            requestBuilder.SetOperationName(operationNames[i]);
            requestBuilder.SetFlags(flags);
            requestBuilder.SetServices(context.RequestServices);

            await _requestInterceptor
                .OnCreateAsync(context, _executor, requestBuilder, context.RequestAborted)
                .ConfigureAwait(false);

            requestBatch[i] = requestBuilder.Build();
        }

        return await _executor
            .ExecuteBatchAsync(
                new OperationRequestBatch(requestBatch, services: context.RequestServices),
                cancellationToken: context.RequestAborted)
            .ConfigureAwait(false);
    }

    public async Task<IResponseStream> ExecuteOperationBatchAsync(
        HttpContext context,
        GraphQLRequest request,
        RequestFlags flags,
        IReadOnlyList<string> operationNames,
        GraphQLServerOptions options)
    {
        ThrowIfBatchSizeExceeded(operationNames.Count, options);

        _diagnosticEvents.StartOperationBatchRequest(context, request, operationNames);

        var requestBatch = new IOperationRequest[operationNames.Count];

        for (var i = 0; i < operationNames.Count; i++)
        {
            var requestBuilder = OperationRequestBuilder.From(request);
            requestBuilder.SetOperationName(operationNames[i]);
            requestBuilder.SetFlags(flags);
            requestBuilder.SetServices(context.RequestServices);

            await _requestInterceptor
                .OnCreateAsync(context, _executor, requestBuilder, context.RequestAborted)
                .ConfigureAwait(false);

            requestBatch[i] = requestBuilder.Build();

            if (requestBatch[i] is VariableBatchRequest variableBatch)
            {
                ThrowIfVariableBatchingDisabled(context, options);
                ThrowIfBatchSizeExceeded(
                    variableBatch.VariableValues.Document.RootElement.GetArrayLength(),
                    options);
            }
        }

        return await _executor
            .ExecuteBatchAsync(
                new OperationRequestBatch(requestBatch, services: context.RequestServices),
                cancellationToken: context.RequestAborted)
            .ConfigureAwait(false);
    }

    public async Task<IResponseStream> ExecuteBatchAsync(
        HttpContext context,
        GraphQLRequest[] requests,
        RequestFlags flags,
        GraphQLServerOptions options)
    {
        ThrowIfBatchSizeExceeded(requests.Length, options);

        _diagnosticEvents.StartBatchRequest(context, requests);

        var requestBatch = new IOperationRequest[requests.Length];

        for (var i = 0; i < requests.Length; i++)
        {
            var requestBuilder = OperationRequestBuilder.From(requests[i]);
            requestBuilder.SetFlags(flags);
            requestBuilder.SetServices(context.RequestServices);

            await _requestInterceptor
                .OnCreateAsync(context, _executor, requestBuilder, context.RequestAborted)
                .ConfigureAwait(false);

            requestBatch[i] = requestBuilder.Build();

            if (requestBatch[i] is VariableBatchRequest variableBatch)
            {
                ThrowIfVariableBatchingDisabled(context, options);
                ThrowIfBatchSizeExceeded(
                    variableBatch.VariableValues.Document.RootElement.GetArrayLength(),
                    options);
            }
        }

        return await _executor
            .ExecuteBatchAsync(
                new OperationRequestBatch(requestBatch, services: context.RequestServices),
                cancellationToken: context.RequestAborted)
            .ConfigureAwait(false);
    }

    private void ThrowIfBatchSizeExceeded(int batchSize, GraphQLServerOptions options)
    {
        var maxBatchSize = options.MaxBatchSize;
        if (maxBatchSize > 0 && batchSize > maxBatchSize)
        {
            var error = Handle(ErrorHelper.BatchSizeExceeded(maxBatchSize));
            throw new GraphQLException(error);
        }
    }

    private void ThrowIfVariableBatchingDisabled(HttpContext context, GraphQLServerOptions options)
    {
        if (!options.Batching.HasFlag(AllowedBatching.VariableBatching))
        {
            _diagnosticEvents.HttpRequestError(
                context,
                Handle(ErrorHelper.VariableBatchingDisabled()));
            var error = Handle(ErrorHelper.InvalidRequest());
            throw new GraphQLException(error);
        }
    }

    public async ValueTask<GraphQLRequest[]> ParseRequestAsync(
        PipeReader requestBody,
        CancellationToken cancellationToken)
    {
        var requests = await _requestParser
            .ParseRequestAsync(requestBody, _skipDocumentBody, cancellationToken)
            .ConfigureAwait(false);
        ValidateParsedRequests(requests);
        return requests;
    }

    public async ValueTask<GraphQLRequest> ParsePersistedOperationRequestAsync(
        string documentId,
        string? operationName,
        PipeReader requestBody,
        CancellationToken cancellationToken)
    {
        var request = await _requestParser
            .ParsePersistedOperationRequestAsync(
                documentId,
                operationName,
                requestBody,
                _skipDocumentBody,
                cancellationToken)
            .ConfigureAwait(false);
        ValidateParsedRequest(request);
        return request;
    }

    public GraphQLRequest ParseRequestFromParams(IQueryCollection parameters)
    {
        var request = _requestParser.ParseRequestFromParams(parameters, _skipDocumentBody);
        ValidateParsedRequest(request);
        return request;
    }

    public GraphQLRequest ParsePersistedOperationRequestFromParams(
        string operationId,
        string? operationName,
        IQueryCollection parameters)
    {
        var request = _requestParser.ParsePersistedOperationRequestFromParams(
            operationId,
            operationName,
            parameters);
        ValidateParsedRequest(request);
        return request;
    }

    public GraphQLRequest[] ParseRequest(string sourceText)
    {
        var requests = _requestParser.ParseRequest(sourceText, _skipDocumentBody);
        ValidateParsedRequests(requests);
        return requests;
    }

    private void ValidateParsedRequest(GraphQLRequest request)
    {
        try
        {
            ThrowIfDocumentBodyNotAllowed(request);
            ThrowIfVariableBatchIsEmpty(request);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private void ValidateParsedRequests(GraphQLRequest[] requests)
    {
        try
        {
            ThrowIfDocumentBodyNotAllowed(requests);
            ThrowIfVariableBatchIsEmpty(requests);
        }
        catch
        {
            foreach (var request in requests)
            {
                request.Dispose();
            }

            throw;
        }
    }

    private void ThrowIfDocumentBodyNotAllowed(GraphQLRequest request)
    {
        if (_skipDocumentBody && request.HasDocumentBody && request.DocumentId is null)
        {
            throw new GraphQLRequestException(_operationNotAllowedError!);
        }
    }

    private void ThrowIfDocumentBodyNotAllowed(GraphQLRequest[] requests)
    {
        foreach (var request in requests)
        {
            ThrowIfDocumentBodyNotAllowed(request);
        }
    }

    private static void ThrowIfVariableBatchIsEmpty(GraphQLRequest request)
    {
        if (request.Variables is { RootElement: { ValueKind: JsonValueKind.Array } variableSets }
            && variableSets.GetArrayLength() == 0)
        {
            throw ErrorHelper.EmptyVariableBatch();
        }
    }

    private static void ThrowIfVariableBatchIsEmpty(GraphQLRequest[] requests)
    {
        foreach (var request in requests)
        {
            ThrowIfVariableBatchIsEmpty(request);
        }
    }

    public ValueTask WriteResultAsync(
        HttpContext context,
        IExecutionResult result,
        AcceptMediaType[] acceptMediaTypes,
        HttpStatusCode? statusCode = null)
        => _responseFormatter.FormatAsync(
            context.Response,
            result,
            acceptMediaTypes,
            statusCode,
            context.RequestAborted);

    public async Task WriteSchemaAsync(
        HttpContext context)
        => await WriteSchemaAsync(context, null).ConfigureAwait(false);

    public async Task WriteSchemaAsync(
        HttpContext context,
        GraphQLSpecVersion? specVersion)
        => await _responseFormatter
            .FormatAsync(context.Response, Schema, Version, specVersion, context.RequestAborted)
            .ConfigureAwait(false);

    public async Task WriteSemanticNonNullSchemaAsync(
        HttpContext context)
        => await WriteSemanticNonNullSchemaAsync(context, null).ConfigureAwait(false);

    public async Task WriteSemanticNonNullSchemaAsync(
        HttpContext context,
        GraphQLSpecVersion? specVersion)
        => await _responseFormatter
            .FormatSemanticNonNullSchemaAsync(
                context.Response,
                Schema,
                Version,
                specVersion,
                context.RequestAborted)
            .ConfigureAwait(false);

    public RequestFlags CreateRequestFlags(AcceptMediaType[] acceptMediaTypes)
        => _responseFormatter.CreateRequestFlags(acceptMediaTypes);
}
