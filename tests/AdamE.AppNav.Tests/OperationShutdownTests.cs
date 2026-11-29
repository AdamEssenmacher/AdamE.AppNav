using AdamE.AppNav.Internal;

namespace AdamE.AppNav.Tests;

public sealed class OperationShutdownTests
{
    [Fact]
    public void SynchronousCancellationWaitsForLastAdmittedOperation()
    {
        using var cancellation = new CancellationTokenSource();
        var cleanupCount = 0;
        var shutdown = new OperationShutdown(
            cancellation,
            () => cleanupCount++,
            "Operation admission count became negative.");

        Assert.True(shutdown.TryBeginOperation());
        shutdown.Start();

        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(shutdown.TryBeginOperation());
        Assert.Equal(0, cleanupCount);

        shutdown.EndOperation();
        shutdown.Start();
        Assert.Equal(1, cleanupCount);
    }

    [Fact]
    public async Task LastOperationWaitsForCancellationCallbackEvenWhenItThrows()
    {
        using var cancellation = new CancellationTokenSource();
        using var releaseCallback = new ManualResetEventSlim();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCount = 0;
        var shutdown = new OperationShutdown(
            cancellation,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                cleanedUp.TrySetResult();
            },
            "Operation admission count became negative.");
        using CancellationTokenRegistration registration = cancellation.Token.Register(() =>
        {
            callbackStarted.SetResult();
            releaseCallback.Wait();
            throw new InvalidOperationException("Injected cancellation callback failure.");
        });

        Assert.True(shutdown.TryBeginOperation());
        shutdown.Start();
        try
        {
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            shutdown.EndOperation();
            shutdown.Start();
            Assert.False(cleanedUp.Task.IsCompleted);
        }
        finally
        {
            releaseCallback.Set();
        }

        await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cleanupCount);
    }
}
