using System.Collections.Immutable;
using System.Diagnostics;

namespace HotChocolate.Fusion.Execution.Nodes;

internal sealed record EventMessageResult(
    int Id,
    Activity? Activity,
    ExecutionStatus Status,
    IDisposable Scope,
    long StartTimestamp,
    long EndTimestamp,
    Exception? Exception,
    ImmutableArray<VariableValues> VariableValueSets,
    ImmutableArray<ExecutionNode> DependentsToExecute = default)
    : IDisposable
{
    public TimeSpan Duration => Stopwatch.GetElapsedTime(StartTimestamp, EndTimestamp);

    /// <summary>
    /// Creates the result with which the subscription node completes for this event.
    /// </summary>
    /// <param name="collectTelemetry">
    /// Defines whether the result carries the telemetry of the event.
    /// </param>
    public ExecutionNodeResult ToNodeResult(bool collectTelemetry)
        => new(
            Id,
            Status,
            DependentsToExecute,
            SkippedDefinitions: default,
            collectTelemetry
                ? new ExecutionNodeTelemetry
                {
                    Activity = Activity,
                    Duration = Duration,
                    VariableValueSets = VariableValueSets
                }
                : null);

    public void Dispose() => Scope.Dispose();
}
