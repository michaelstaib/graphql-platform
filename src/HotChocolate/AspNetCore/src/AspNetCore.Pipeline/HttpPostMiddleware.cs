using HotChocolate.AspNetCore.Instrumentation;
using Microsoft.AspNetCore.Http;
using HttpRequestDelegate = Microsoft.AspNetCore.Http.RequestDelegate;

namespace HotChocolate.AspNetCore;

public sealed class HttpPostMiddleware(
    HttpRequestDelegate next,
    HttpRequestExecutorProxy executor,
    GraphQLServerOptions baseOptions)
    : HttpPostMiddlewareBase(next, executor, baseOptions)
{
    /// <summary>
    /// Handles a POST request with JSON content. The returned task completes successfully when
    /// the request is canceled.
    /// </summary>
    internal async Task InvokeJsonPostAsync(HttpContext context)
    {
        try
        {
            var ct = context.RequestAborted;
            var session = await Executor.GetOrCreateSessionAsync(ct).ConfigureAwait(false);

            using (session.DiagnosticEvents.ExecuteHttpRequest(context, HttpRequestKind.HttpPost))
            {
                await HandleRequestAsync(context, session, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // we just catch cancellations here and do nothing.
        }
    }
}
