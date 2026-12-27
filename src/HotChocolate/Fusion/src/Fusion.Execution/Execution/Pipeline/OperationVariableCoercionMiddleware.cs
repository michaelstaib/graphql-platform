using System.Collections.Immutable;
using System.Runtime.InteropServices;
using HotChocolate.Execution;
using HotChocolate.Execution.Instrumentation;
using HotChocolate.Execution.Pipeline;
using HotChocolate.Language;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Fusion.Execution.Pipeline;

internal sealed class OperationVariableCoercionMiddleware : RequestPipelineStep
{
    private static readonly ImmutableArray<IVariableValueCollection> s_noVariables = [VariableValueCollection.Empty];
    private readonly RequestPipelineStep _next;
    private readonly ICoreExecutionDiagnosticEvents _diagnosticEvents;
    private readonly bool _ignoreAdditionalInputFields;

    private OperationVariableCoercionMiddleware(
        RequestDelegate next,
        ICoreExecutionDiagnosticEvents diagnosticEvents,
        FusionRequestOptions options)
    {
        _next = FromDelegate(next);
        _diagnosticEvents = diagnosticEvents;
        _ignoreAdditionalInputFields = options.IgnoreAdditionalInputFields;
    }

    public override ValueTask InvokeAsync(RequestContext context)
    {
        var operation = context.GetNormalizedOperation();

        if (!TryCoerceVariables(
            context,
            operation.VariableDefinitions,
            _diagnosticEvents,
            _ignoreAdditionalInputFields))
        {
            return default;
        }

        return _next.InvokeAsync(context);
    }

    private static bool TryCoerceVariables(
        RequestContext context,
        IReadOnlyList<VariableDefinitionNode> variableDefinitions,
        ICoreExecutionDiagnosticEvents diagnosticEvents,
        bool ignoreAdditionalInputFields)
    {
        if (context.VariableValues.Length > 0)
        {
            return true;
        }

        if (variableDefinitions.Count == 0)
        {
            context.VariableValues = s_noVariables;
            return true;
        }

        if (context.Request is OperationRequest operationRequest)
        {
            using (diagnosticEvents.CoerceVariables(context))
            {
                if (VariableCoercionHelper.TryCoerceVariableValues(
                    context,
                    context.Schema,
                    variableDefinitions,
                    operationRequest.VariableValues?.Document.RootElement ?? default,
                    ignoreAdditionalInputFields,
                    out var coercedValues,
                    out var error))
                {
                    context.VariableValues = [new VariableValueCollection(coercedValues)];
                    return true;
                }

                context.Result = OperationResult.FromError(error);
                return false;
            }
        }

        if (context.Request is VariableBatchRequest variableBatchRequest)
        {
            using (diagnosticEvents.CoerceVariables(context))
            {
                var variableValuesSetInput = variableBatchRequest.VariableValues.Document.RootElement;
                var variableValuesSet = new IVariableValueCollection[variableValuesSetInput.GetArrayLength()];
                var i = 0;

                foreach (var variableValuesInput in variableValuesSetInput.EnumerateArray())
                {
                    if (VariableCoercionHelper.TryCoerceVariableValues(
                        context,
                        context.Schema,
                        variableDefinitions,
                        variableValuesInput,
                        ignoreAdditionalInputFields,
                        out var coercedValues,
                        out var error))
                    {
                        variableValuesSet[i++] = new VariableValueCollection(coercedValues);
                    }
                    else
                    {
                        context.Result = OperationResult.FromError(error);
                        return false;
                    }
                }

                context.VariableValues = ImmutableCollectionsMarshal.AsImmutableArray(variableValuesSet);
                return true;
            }
        }

        throw new NotSupportedException("Request type not supported.");
    }

    public static RequestMiddlewareConfiguration Create()
        => new RequestMiddlewareConfiguration(
            (fc, next) =>
            {
                var diagnosticEvents = fc.SchemaServices.GetRequiredService<ICoreExecutionDiagnosticEvents>();
                var options = fc.SchemaServices.GetRequiredService<FusionRequestOptions>();
                var middleware = new OperationVariableCoercionMiddleware(
                    next,
                    diagnosticEvents,
                    options);
                return middleware.Delegate;
            },
            WellKnownRequestMiddleware.OperationVariableCoercionMiddleware);
}
