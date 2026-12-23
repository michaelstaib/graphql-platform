namespace HotChocolate.Execution;

public sealed class ExecutionConcurrencyGateTests
{
    [Fact]
    public async Task Release_Should_AdmitWaitersInOrder_When_SeveralAreQueued()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        await gate.WaitAsync(cancellationToken);
        var first = gate.WaitAsync(cancellationToken);
        var second = gate.WaitAsync(cancellationToken);
        var third = gate.WaitAsync(cancellationToken);

        // act
        gate.Release();
        await first;
        var secondCompletedEarly = second.IsCompleted;

        gate.Release();
        await second;
        var thirdCompletedEarly = third.IsCompleted;

        gate.Release();
        await third;
        gate.Release();

        // assert
        Assert.False(secondCompletedEarly);
        Assert.False(thirdCompletedEarly);
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_LeaveQueueWithoutSlot_When_CanceledWhileQueued()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        using var cts = new CancellationTokenSource();
        await gate.WaitAsync(cancellationToken);
        var first = gate.WaitAsync(cancellationToken);
        var canceled = gate.WaitAsync(cts.Token);
        var last = gate.WaitAsync(cancellationToken);

        // act
        await cts.CancelAsync();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await canceled);

        // assert
        Assert.Equal(cts.Token, exception.CancellationToken);

        gate.Release();
        await first;
        gate.Release();
        await last;
        gate.Release();
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_KeepSlotCount_When_CancellationRacesWithRelease()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        using var barrier = new Barrier(participantCount: 2);
        await gate.WaitAsync(cancellationToken);

        // act
        // every round starts and ends with the slot held.
        for (var i = 0; i < 2_000; i++)
        {
            using var cts = new CancellationTokenSource();
            var wait = gate.WaitAsync(cts.Token);
            var cancel = Task.Run(
                () =>
                {
                    barrier.SignalAndWait(cancellationToken);
                    cts.Cancel();
                },
                cancellationToken);

            barrier.SignalAndWait(cancellationToken);
            gate.Release();

            try
            {
                await wait;
            }
            catch (OperationCanceledException)
            {
                // the cancellation was first, so the released slot is still free.
                await gate.WaitAsync(cancellationToken);
            }

            // the next wait can use the same waiter while the earlier source is still canceling.
            var next = gate.WaitAsync(cancellationToken);
            await cancel;
            gate.Release();
            await next;
        }

        gate.Release();

        // assert
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_StayQueued_When_TokenOfEarlierWaitIsCanceled()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        using var earlierCts = new CancellationTokenSource();
        using var laterCts = new CancellationTokenSource();
        await gate.WaitAsync(laterCts.Token);
        var earlier = gate.WaitAsync(earlierCts.Token);
        gate.Release();
        await earlier;
        var later = gate.WaitAsync(laterCts.Token);

        // act
        await earlierCts.CancelAsync();
        var completedByEarlierToken = later.IsCompleted;
        gate.Release();
        await later;
        gate.Release();

        // assert
        Assert.False(completedByEarlierToken);
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_KeepSlotCount_When_CancellationRacesWithQueueing()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        using var barrier = new Barrier(participantCount: 2);
        await gate.WaitAsync(cancellationToken);
        var canceledWaits = 0;

        // act
        for (var i = 0; i < 2_000; i++)
        {
            using var cts = new CancellationTokenSource();
            var cancel = Task.Run(
                () =>
                {
                    barrier.SignalAndWait(cancellationToken);
                    cts.Cancel();
                },
                cancellationToken);

            barrier.SignalAndWait(cancellationToken);
            var wait = gate.WaitAsync(cts.Token);

            try
            {
                await wait;
            }
            catch (OperationCanceledException)
            {
                canceledWaits++;
            }

            await cancel;
        }

        gate.Release();

        // assert
        Assert.Equal(2_000, canceledWaits);
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_CancelWithoutTakingSlot_When_TokenIsAlreadyCanceled()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var canceledToken = new CancellationToken(canceled: true);

        // act
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await gate.WaitAsync(canceledToken));

        // assert
        Assert.Equal(canceledToken, exception.CancellationToken);
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public void Release_Should_Throw_When_ReleasedMoreOftenThanAcquired()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 2);

        // act
        void Act() => gate.Release();

        // assert
        Assert.Throws<SemaphoreFullException>(Act);
    }

    [Fact]
    public async Task Release_Should_NotRunContinuationInline_When_WaiterIsAdmitted()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        await gate.WaitAsync(cancellationToken);
        var ranOnThreadPool = ContinuesOnThreadPoolAsync(gate.WaitAsync(cancellationToken));

        // act
        // a dedicated thread is never a thread pool thread, so an inline continuation is visible.
        var releasing = new Thread(gate.Release);
        releasing.Start();

        // assert
        Assert.True(await ranOnThreadPool.WaitAsync(cancellationToken));
    }

    [Fact]
    public async Task GetResult_Should_ThrowAndKeepWaiterQueued_When_WaitIsPending()
    {
        // arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        await gate.WaitAsync(cancellationToken);
        var wait = gate.WaitAsync(cancellationToken);

        // act
        void Act() => ReadResult(wait);
        var exception = Assert.Throws<InvalidOperationException>(Act);

        // assert
        Assert.Equal("The wait for an execution slot has not completed yet.", exception.Message);

        gate.Release();
        await wait;
        gate.Release();
        AssertAllSlotsFree(gate, slots: 1);
    }

    [Fact]
    public async Task WaitAsync_Should_NotAllocate_When_AdmittedWaiterIsUsedAgain()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        using var cts = new CancellationTokenSource();
        await gate.WaitAsync(cts.Token);

        for (var i = 0; i < 10; i++)
        {
            var earlier = StartWait(gate, cts.Token, out _);
            gate.Release();
            await earlier;
        }

        // act
        var wait = StartWait(gate, cts.Token, out var allocated);

        // assert
        Assert.False(wait.IsCompleted);
        Assert.Equal(0, allocated);

        gate.Release();
        await wait;
    }

    [Fact]
    public async Task WaitAsync_Should_NotAllocate_When_CanceledWaiterIsUsedAgain()
    {
        // arrange
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        await gate.WaitAsync(TestContext.Current.CancellationToken);

        for (var i = 0; i < 10; i++)
        {
            using var cts = new CancellationTokenSource();
            var canceled = StartWait(gate, cts.Token, out _);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);
        }

        // act
        // a token that cannot be canceled keeps the registration out of the measurement.
        var wait = StartWait(gate, CancellationToken.None, out var allocated);

        // assert
        Assert.False(wait.IsCompleted);
        Assert.Equal(0, allocated);

        gate.Release();
        await wait;
    }

    [Fact]
    public async Task Release_Should_AdmitEveryWaiter_When_MoreWaitThanTheGateKeeps()
    {
        // arrange
        const int waiterCount = 300;
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ExecutionConcurrencyGate(maxConcurrentExecutions: 1);
        var admitted = 0;

        // act
        // the second round uses both kept and new waiters.
        for (var round = 0; round < 2; round++)
        {
            await gate.WaitAsync(cancellationToken);
            var waits = new Task[waiterCount];

            for (var i = 0; i < waits.Length; i++)
            {
                waits[i] = EnterAndLeaveAsync();
            }

            gate.Release();
            await Task.WhenAll(waits);
        }

        // assert
        Assert.Equal(2 * waiterCount, admitted);
        AssertAllSlotsFree(gate, slots: 1);

        async Task EnterAndLeaveAsync()
        {
            await gate.WaitAsync(cancellationToken);
            admitted++;
            gate.Release();
        }
    }

    /// <summary>
    /// Returns whether the code behind the wait runs on a thread pool thread.
    /// </summary>
    private static async Task<bool> ContinuesOnThreadPoolAsync(ValueTask wait)
    {
        await wait.ConfigureAwait(false);
        return Thread.CurrentThread.IsThreadPoolThread;
    }

    private static void ReadResult(ValueTask wait) => wait.GetAwaiter().GetResult();

    private static ValueTask StartWait(
        ExecutionConcurrencyGate gate,
        CancellationToken cancellationToken,
        out long allocated)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var wait = gate.WaitAsync(cancellationToken);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return wait;
    }

    private static void AssertAllSlotsFree(ExecutionConcurrencyGate gate, int slots)
    {
        var acquired = 0;

        while (acquired < slots
            && gate.WaitAsync(CancellationToken.None).IsCompletedSuccessfully)
        {
            acquired++;
        }

        for (var i = 0; i < acquired; i++)
        {
            gate.Release();
        }

        Assert.Equal(slots, acquired);
        Assert.Throws<SemaphoreFullException>(gate.Release);
    }
}
