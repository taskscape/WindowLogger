using WindowLoggerTray;

namespace WindowLogger.Tests;

public sealed class TrayHistoryTests
{
    [Test]
    public void History_change_is_skipped_when_stopping_the_collector_fails()
    {
        bool changed = false;
        Assert.ThrowsAsync<TimeoutException>(() => TrayController.RunWithCollectorStoppedAsync(
            () => Task.FromException(new TimeoutException()),
            () => new CollectorReservation(),
            () => { changed = true; return Task.CompletedTask; }));
        Assert.That(changed, Is.False);
    }

    [Test]
    public void History_change_is_skipped_when_another_collector_has_started()
    {
        bool changed = false;
        Assert.ThrowsAsync<InvalidOperationException>(() => TrayController.RunWithCollectorStoppedAsync(
            () => Task.CompletedTask,
            () => null,
            () => { changed = true; return Task.CompletedTask; }));
        Assert.That(changed, Is.False);
    }

    [Test]
    public void Collector_reservation_spans_the_asynchronous_history_change_and_is_released_after_failure()
    {
        var reservation = new CollectorReservation();
        var finishChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task change = TrayController.RunWithCollectorStoppedAsync(
            () => Task.CompletedTask, () => reservation, () => finishChange.Task);

        Assert.That(reservation.Disposed, Is.False);
        finishChange.SetException(new IOException("Import failed."));
        Assert.ThrowsAsync<IOException>(() => change);
        Assert.That(reservation.Disposed, Is.True);
    }

    private sealed class CollectorReservation : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
