using System.Collections.Immutable;

namespace HotChocolate.Fusion.Execution.Nodes;

/// <summary>
/// The result of a completed node.
/// </summary>
/// <param name="Id">The ID of the node.</param>
/// <param name="Status">The status of the node.</param>
/// <param name="DependentsToExecute">
/// The dependents that the node selected for execution. Every other dependent is skipped.
/// The default value means that the node made no selection and all of them can run.
/// </param>
/// <param name="SkippedDefinitions">
/// The operation definitions that the node skipped. The default value means none.
/// </param>
/// <param name="Telemetry">
/// The telemetry of the node, or <c>null</c> when telemetry is not collected.
/// </param>
internal readonly record struct ExecutionNodeResult(
    int Id,
    ExecutionStatus Status,
    ImmutableArray<ExecutionNode> DependentsToExecute,
    ImmutableArray<IOperationPlanNode> SkippedDefinitions,
    ExecutionNodeTelemetry? Telemetry);
