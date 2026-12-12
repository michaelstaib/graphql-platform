using HotChocolate.Execution.DependencyInjection;
using HotChocolate.Execution.Processing;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;

namespace HotChocolate.Execution;

public class DeferTaskFailureTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Defer_Should_CompleteTheFragmentWithErrors_When_TheBranchFailsAfterItsWorkSettled()
    {
        // arrange
        var contexts = new RecordingContextOwnerFactory.Contexts();
        var initialDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = await CreateExecutorAsync(contexts, initialDelivered.Task);

        // act
        var payloads = await ReadPayloadsAsync(executor, "{ root ... @defer { deferred } }", initialDelivered);

        // assert
        payloads.MatchInlineSnapshots(
        [
            """
            {
              "data": {
                "root": "root"
              },
              "pending": [
                {
                  "id": "2",
                  "path": []
                }
              ],
              "hasNext": true
            }
            """,
            """
            {
              "completed": [
                {
                  "id": "2",
                  "errors": [
                    {
                      "message": "Unexpected Execution Error",
                      "path": []
                    }
                  ]
                }
              ],
              "hasNext": false
            }
            """
        ]);
    }

    [Fact]
    public async Task Defer_Should_PreserveVariableIndex_When_TheBranchFailsAfterSettlingInAVariableBatch()
    {
        // arrange
        var contexts = new RecordingContextOwnerFactory.Contexts();
        var initialDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = await CreateExecutorAsync(contexts, initialDelivered.Task);
        var request = OperationRequestBuilder.New()
            .SetDocument("query($v: String) { root ... @defer { deferred(v: $v) } }")
            .SetVariableValues(
            [
                new Dictionary<string, object?> { ["v"] = "a" },
                new Dictionary<string, object?> { ["v"] = "b" }
            ])
            .Build();

        // act
        var payloads = await ReadBatchPayloadsAsync(executor, request, initialDelivered);
        var ordered = payloads
            .OrderBy(p => p.Contains("\"variableIndex\": 0", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(p => p.Contains("\"data\"", StringComparison.Ordinal) ? 0 : 1)
            .ToArray();

        // assert
        ordered.MatchInlineSnapshots(
        [
            """
            {
              "variableIndex": 0,
              "data": {
                "root": "root"
              },
              "pending": [
                {
                  "id": "3",
                  "path": []
                }
              ],
              "hasNext": true
            }
            """,
            """
            {
              "variableIndex": 0,
              "completed": [
                {
                  "id": "3",
                  "errors": [
                    {
                      "message": "Unexpected Execution Error",
                      "path": []
                    }
                  ]
                }
              ],
              "hasNext": false
            }
            """,
            """
            {
              "variableIndex": 1,
              "data": {
                "root": "root"
              },
              "pending": [
                {
                  "id": "5",
                  "path": []
                }
              ],
              "hasNext": true
            }
            """,
            """
            {
              "variableIndex": 1,
              "completed": [
                {
                  "id": "5",
                  "errors": [
                    {
                      "message": "Unexpected Execution Error",
                      "path": []
                    }
                  ]
                }
              ],
              "hasNext": false
            }
            """
        ]);
    }

    private static async Task<List<string>> ReadPayloadsAsync(
        IRequestExecutor executor,
        string query,
        TaskCompletionSource initialDelivered)
    {
        return await Task.Run(
                async () =>
                {
                    await using var result = await executor.ExecuteAsync(
                        query,
                        TestContext.Current.CancellationToken);
                    var payloads = new List<string>();

                    await foreach (var payload in Assert.IsType<ResponseStream>(result)
                        .ReadResultsAsync()
                        .WithCancellation(TestContext.Current.CancellationToken))
                    {
                        await using var cleanup = payload;
                        payloads.Add(payload.ToJson());
                        initialDelivered.TrySetResult();
                    }

                    return payloads;
                },
                TestContext.Current.CancellationToken)
            .WaitAsync(s_timeout, TestContext.Current.CancellationToken);
    }

    private static async Task<List<string>> ReadBatchPayloadsAsync(
        IRequestExecutor executor,
        IOperationRequest request,
        TaskCompletionSource initialDelivered)
    {
        return await Task.Run(
                async () =>
                {
                    await using var result = await executor.ExecuteAsync(
                        request,
                        TestContext.Current.CancellationToken);
                    var batch = Assert.IsType<OperationResultBatch>(result);
                    var payloads = new List<string>();

                    foreach (var item in batch.Results)
                    {
                        await foreach (var payload in Assert.IsType<ResponseStream>(item)
                            .ReadResultsAsync()
                            .WithCancellation(TestContext.Current.CancellationToken))
                        {
                            await using var cleanup = payload;
                            payloads.Add(payload.ToJson());
                            initialDelivered.TrySetResult();
                        }
                    }

                    return payloads;
                },
                TestContext.Current.CancellationToken)
            .WaitAsync(s_timeout, TestContext.Current.CancellationToken);
    }

    private static ValueTask<IRequestExecutor> CreateExecutorAsync(
        RecordingContextOwnerFactory.Contexts contexts,
        Task initialDelivered)
    {
        var builder = new ServiceCollection()
            .AddGraphQL()
            .AddQueryType(
                descriptor =>
                {
                    descriptor.Field("root").Type<StringType>().Resolve("root");
                    descriptor
                        .Field("deferred")
                        .Argument("v", a => a.Type<StringType>())
                        .Type<StringType>()
                        .Resolve(async _ =>
                        {
                            await initialDelivered.ConfigureAwait(false);

                            // the build of the deferred result runs after this resolver settled.
                            foreach (var context in contexts.Snapshot())
                            {
                                context.Result.NonNullViolations = null!;
                            }

                            return "deferred";
                        });
                })
            .ModifyOptions(options => options.EnableDefer = true);

        builder.Services.AddSingleton<IFactory<OperationContextOwner>>(
            sp => new RecordingContextOwnerFactory(
                new OperationContextOwnerFactory(sp.GetRequiredService<ObjectPool<OperationContext>>()),
                contexts));

        return builder.BuildRequestExecutorAsync();
    }

    private sealed class RecordingContextOwnerFactory(
        IFactory<OperationContextOwner> inner,
        RecordingContextOwnerFactory.Contexts contexts)
        : IFactory<OperationContextOwner>
    {
        public OperationContextOwner Create()
        {
            var owner = inner.Create();
            contexts.Add(owner.OperationContext);
            return owner;
        }

        public sealed class Contexts
        {
            private readonly List<OperationContext> _contexts = [];

            public OperationContext[] Snapshot()
            {
                lock (_contexts)
                {
                    return [.. _contexts];
                }
            }

            public void Add(OperationContext context)
            {
                lock (_contexts)
                {
                    _contexts.Add(context);
                }
            }
        }
    }
}
