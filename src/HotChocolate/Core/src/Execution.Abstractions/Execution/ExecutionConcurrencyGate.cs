using HotChocolate.Execution.Pipeline;

namespace HotChocolate.Execution;

/// <summary>
/// Limits the number of GraphQL executions that can run simultaneously against a
/// single <see cref="IRequestExecutor"/>. The gate is shared by the request pipeline
/// (for queries, mutations, and subscription handshakes) and the subscription event
/// loop (for each inbound event), so that one in-flight execution equals one slot
/// regardless of transport.
/// </summary>
public sealed class ExecutionConcurrencyGate
{
    private const int MaxPooledWaiters = 256;

    private readonly Lock _lock = new();
    private readonly int _maxSlots;

    // A slot is only free while no waiter is queued.
    private int _freeSlots;
    private ExecutionConcurrencyGateWaiter? _firstQueued;
    private ExecutionConcurrencyGateWaiter? _lastQueued;
    private ExecutionConcurrencyGateWaiter? _firstPooled;
    private int _pooledWaiters;

    /// <summary>
    /// Initializes a new instance of <see cref="ExecutionConcurrencyGate"/>.
    /// </summary>
    /// <param name="maxConcurrentExecutions">
    /// The maximum number of concurrent executions allowed. A value of <c>null</c>
    /// or <c>&lt;= 0</c> disables the gate.
    /// </param>
    public ExecutionConcurrencyGate(int? maxConcurrentExecutions)
    {
        if (maxConcurrentExecutions is { } max and > 0)
        {
            _maxSlots = max;
            _freeSlots = max;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the gate is enabled.
    /// </summary>
    public bool IsEnabled => _maxSlots > 0;

    /// <summary>
    /// Asynchronously waits for a slot to become available. Slots are handed out in the
    /// order of the calls.
    /// </summary>
    /// <param name="cancellationToken">
    /// The cancellation token to observe while waiting.
    /// </param>
    /// <returns>
    /// A task that must be awaited exactly once and whose result cannot be read while it is
    /// pending. Call <see cref="ValueTask.AsTask"/> once to block on it or to await it repeatedly.
    /// </returns>
    public ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return ValueTask.CompletedTask;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        ExecutionConcurrencyGateWaiter waiter;

        lock (_lock)
        {
            if (_freeSlots > 0)
            {
                _freeSlots--;
                return ValueTask.CompletedTask;
            }

            waiter = RentWaiter();
            AddToQueue(waiter);
        }

        waiter.RegisterCancellation(cancellationToken);
        return waiter.Task;
    }

    /// <summary>
    /// Releases a previously acquired slot.
    /// </summary>
    /// <exception cref="SemaphoreFullException">
    /// The gate was released more often than it was acquired.
    /// </exception>
    public void Release()
    {
        if (!IsEnabled)
        {
            return;
        }

        ExecutionConcurrencyGateWaiter? waiter;

        lock (_lock)
        {
            waiter = _firstQueued;

            if (waiter is not null)
            {
                RemoveFromQueue(waiter);
            }
            else if (_freeSlots < _maxSlots)
            {
                _freeSlots++;
            }
            else
            {
                throw ThrowHelper.ExecutionConcurrencyGate_ReleasedTooOften();
            }
        }

        waiter?.Admit();
    }

    /// <summary>
    /// Takes a waiter out of the queue. Returns <c>false</c> when it is no longer queued.
    /// </summary>
    internal bool TryRemoveFromQueue(ExecutionConcurrencyGateWaiter waiter)
    {
        lock (_lock)
        {
            if (!waiter.IsQueued)
            {
                return false;
            }

            RemoveFromQueue(waiter);
            return true;
        }
    }

    /// <summary>
    /// Takes back a waiter whose wait is over, so that a later wait can use it.
    /// </summary>
    internal void ReturnWaiter(ExecutionConcurrencyGateWaiter waiter)
    {
        lock (_lock)
        {
            if (_pooledWaiters < MaxPooledWaiters)
            {
                waiter.Next = _firstPooled;
                _firstPooled = waiter;
                _pooledWaiters++;
            }
        }
    }

    private ExecutionConcurrencyGateWaiter RentWaiter()
    {
        if (_firstPooled is not { } waiter)
        {
            return new ExecutionConcurrencyGateWaiter(this);
        }

        _firstPooled = waiter.Next;
        _pooledWaiters--;
        waiter.Next = null;
        return waiter;
    }

    private void AddToQueue(ExecutionConcurrencyGateWaiter waiter)
    {
        waiter.IsQueued = true;
        waiter.Previous = _lastQueued;

        if (_lastQueued is null)
        {
            _firstQueued = waiter;
        }
        else
        {
            _lastQueued.Next = waiter;
        }

        _lastQueued = waiter;
    }

    private void RemoveFromQueue(ExecutionConcurrencyGateWaiter waiter)
    {
        if (waiter.Previous is null)
        {
            _firstQueued = waiter.Next;
        }
        else
        {
            waiter.Previous.Next = waiter.Next;
        }

        if (waiter.Next is null)
        {
            _lastQueued = waiter.Previous;
        }
        else
        {
            waiter.Next.Previous = waiter.Previous;
        }

        waiter.IsQueued = false;
        waiter.Previous = null;
        waiter.Next = null;
    }
}
