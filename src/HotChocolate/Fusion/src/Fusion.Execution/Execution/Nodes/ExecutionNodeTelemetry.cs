using System.Collections.Immutable;
using System.Diagnostics;

namespace HotChocolate.Fusion.Execution.Nodes;

/// <summary>
/// The telemetry of a completed node.
/// </summary>
internal sealed class ExecutionNodeTelemetry
{
    public Activity? Activity { get; init; }

    public TimeSpan Duration { get; init; }

    public ImmutableArray<VariableValues> VariableValueSets { get; init; } = [];

    public (Uri? Uri, string? ContentType) TransportDetails { get; init; }
}
