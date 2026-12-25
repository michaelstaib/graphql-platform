using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using RequestDelegate = Microsoft.AspNetCore.Http.RequestDelegate;

namespace HotChocolate.AspNetCore;

internal static class MiddlewareFactory
{
    internal static Func<RequestDelegate, RequestDelegate> CreateCancellationMiddleware()
    {
        return next => async context =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // we just catch cancellations here and do nothing.
            }
        };
    }

    /// <summary>
    /// Creates a middleware that never throws synchronously. A cancellation thrown by the next
    /// middleware completes the request, and any other exception is returned as a faulted task.
    /// </summary>
    internal static Func<RequestDelegate, RequestDelegate> CreateSynchronousExceptionMiddleware()
    {
        return next => context =>
        {
            try
            {
                return next(context);
            }
            catch (OperationCanceledException)
            {
                // we just catch cancellations here and do nothing.
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        };
    }

    /// <summary>
    /// Creates a middleware that handles every POST request with JSON content, including its
    /// asynchronous cancellation, and passes any other request to the next middleware.
    /// </summary>
    internal static Func<RequestDelegate, RequestDelegate> CreateHttpJsonPostMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new HttpPostMiddleware(next, executor, serverOptions);
            return context => HttpMethods.IsPost(context.Request.Method)
                && context.ParseContentType() is RequestContentType.Json
                    ? middleware.InvokeJsonPostAsync(context)
                    : next(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateWebSocketSubscriptionMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new WebSocketSubscriptionMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    /// <summary>
    /// Creates a middleware that handles every request as a WebSocket request and never calls the
    /// next middleware.
    /// </summary>
    internal static Func<RequestDelegate, RequestDelegate> CreateWebSocketSessionMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new WebSocketSubscriptionMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeSessionAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpContentNegotiationMiddleware(
        PathString? path)
    {
        return next =>
        {
            var middleware = new HttpContentNegotiationMiddleware(next, path);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpPostMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new HttpPostMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpMultipartMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions,
        IOptions<FormOptions> formOptions)
    {
        return next =>
        {
            var middleware = new HttpMultipartMiddleware(next, executor, serverOptions, formOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpQueryMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new HttpQueryMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpGetMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new HttpGetMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpGetSchemaMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions,
        PathString path,
        MiddlewareRoutingType routingType)
    {
        return next =>
        {
            var middleware = new HttpGetSchemaMiddleware(next, executor, serverOptions, path, routingType);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpGetSemanticNonNullSchemaMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions)
    {
        return next =>
        {
            var middleware = new HttpGetSemanticNonNullSchemaMiddleware(next, executor, serverOptions);
            return context => middleware.InvokeAsync(context);
        };
    }

    internal static Func<RequestDelegate, RequestDelegate> CreateHttpUnsupportedRequestMiddleware(
        HttpRequestExecutorProxy executor,
        GraphQLServerOptions serverOptions,
        PathString? path)
    {
        return next =>
        {
            var middleware = new HttpUnsupportedRequestMiddleware(
                next,
                executor,
                serverOptions,
                path);
            return context => middleware.InvokeAsync(context);
        };
    }
}
