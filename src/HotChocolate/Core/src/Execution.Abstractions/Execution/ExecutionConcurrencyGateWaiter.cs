using System.Threading.Tasks.Sources;
using HotChocolate.Execution.Pipeline;

namespace HotChocolate.Execution;

/// <summary>
/// Represents one wait for a slot of an <see cref="ExecutionConcurrencyGate"/>. The waiter
/// belongs to that wait until its result is read, and then goes back to the gate.
/// </summary>
internal sealed class ExecutionConcurrencyGateWaiter : IValueTaskSource
{
    private readonly ExecutionConcurrencyGate _gate;
    private ManualResetValueTaskSourceCore<bool> _source;
    private CancellationTokenRegistration _cancellation;

    public ExecutionConcurrencyGateWaiter(ExecutionConcurrencyGate gate)
    {
        _gate = gate;
        _source.RunContinuationsAsynchronously = true;
    }

    /// <summary>
    /// Gets or sets the waiter in front of this one. Guarded by the lock of the gate.
    /// </summary>
    public ExecutionConcurrencyGateWaiter? Previous { get; set; }

    /// <summary>
    /// Gets or sets the waiter behind this one. Guarded by the lock of the gate.
    /// </summary>
    public ExecutionConcurrencyGateWaiter? Next { get; set; }

    /// <summary>
    /// Gets or sets whether this waiter is in the queue. Guarded by the lock of the gate.
    /// The side that takes the waiter out of the queue is the one that completes it.
    /// </summary>
    public bool IsQueued { get; set; }

    /// <summary>
    /// Gets the task of the current wait.
    /// </summary>
    public ValueTask Task => new(this, _source.Version);

    /// <summary>
    /// Cancels the wait when <paramref name="cancellationToken"/> is canceled while this
    /// waiter is queued. Must be called before <see cref="Task"/> is handed out.
    /// </summary>
    public void RegisterCancellation(CancellationToken cancellationToken)
        => _cancellation = cancellationToken.UnsafeRegister(
            static (state, token) => ((ExecutionConcurrencyGateWaiter)state!).Cancel(token),
            this);

    /// <summary>
    /// Completes the wait with a slot. The waiter must have been taken out of the queue.
    /// </summary>
    public void Admit() => _source.SetResult(true);

    private void Cancel(CancellationToken cancellationToken)
    {
        if (_gate.TryRemoveFromQueue(this))
        {
            _source.SetException(
                ThrowHelper.ExecutionConcurrencyGate_WaitCanceled(cancellationToken));
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);

    void IValueTaskSource.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
        => _source.OnCompleted(continuation, state, token, flags);

    void IValueTaskSource.GetResult(short token)
    {
        // GetStatus rejects the token of an earlier wait.
        if (_source.GetStatus(token) is ValueTaskSourceStatus.Pending)
        {
            throw ThrowHelper.ExecutionConcurrencyGate_WaitNotCompleted();
        }

        // Disposing waits for a running callback, so no callback of this wait outlives it.
        _cancellation.Dispose();
        _cancellation = default;

        try
        {
            _source.GetResult(token);
        }
        finally
        {
            _source.Reset();
            _gate.ReturnWaiter(this);
        }
    }
}
