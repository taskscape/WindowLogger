using WindowLogger.Shared.Activity;

namespace WindowLogger.Tests;

public sealed class CollectorPauseTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task Pause_waits_for_capture_and_session_end_then_resume_wakes_the_collector()
    {
        using var controller = CollectorPauseControl.Create(startPaused: false);
        using var collector = CollectorPauseControl.Open(controller.Name);
        using var cancellation = new CancellationTokenSource();
        using var captureStarted = new ManualResetEventSlim();
        using var finishCapture = new ManualResetEventSlim();
        using var closingSession = new ManualResetEventSlim();
        using var finishSession = new ManualResetEventSlim();
        using var resumed = new ManualResetEventSlim();

        Task polling = Task.Run(() => Program.Poll(
            collector,
            startPaused: false,
            pollInterval: TimeSpan.FromMinutes(1),
            captureWindow: afterPause =>
            {
                if (afterPause)
                {
                    resumed.Set();
                    return;
                }
                captureStarted.Set();
                finishCapture.Wait(cancellation.Token);
            },
            endSession: () =>
            {
                closingSession.Set();
                finishSession.Wait(cancellation.Token);
            },
            cancellation.Token));

        try
        {
            Assert.That(captureStarted.Wait(TestTimeout), Is.True);
            Assert.That(controller.TryRequestPause(true), Is.True);
            Assert.That(controller.State, Is.EqualTo(CollectorPauseState.Pausing));
            Assert.That(controller.TryRequestPause(false), Is.False);
            Assert.That(closingSession.IsSet, Is.False);

            finishCapture.Set();
            Assert.That(closingSession.Wait(TestTimeout), Is.True);
            Assert.That(controller.State, Is.EqualTo(CollectorPauseState.Pausing));

            finishSession.Set();
            Assert.That(SpinWait.SpinUntil(() => controller.State == CollectorPauseState.Paused, TestTimeout), Is.True);
            Assert.That(controller.TryRequestPause(false), Is.True);
            Assert.That(resumed.Wait(TestTimeout), Is.True);
            Assert.That(SpinWait.SpinUntil(() => controller.State == CollectorPauseState.Tracking, TestTimeout), Is.True);
        }
        finally
        {
            cancellation.Cancel();
            await polling.WaitAsync(TestTimeout);
        }
    }

    [Test]
    public async Task Starting_paused_is_acknowledged_without_capturing_a_window()
    {
        using var controller = CollectorPauseControl.Create(startPaused: true);
        using var collector = CollectorPauseControl.Open(controller.Name);
        using var cancellation = new CancellationTokenSource();
        bool captured = false;

        Assert.That(controller.State, Is.EqualTo(CollectorPauseState.Pausing));
        Task polling = Task.Run(() => Program.Poll(
            collector, startPaused: false, TimeSpan.FromMinutes(1),
            captureWindow: _ => captured = true, endSession: () => { }, cancellation.Token));

        try
        {
            Assert.That(SpinWait.SpinUntil(() => controller.State == CollectorPauseState.Paused, TestTimeout), Is.True);
        }
        finally
        {
            cancellation.Cancel();
            await polling.WaitAsync(TestTimeout);
        }

        Assert.That(captured, Is.False);
    }

    [Test]
    public async Task Maintenance_wakes_the_collector_while_capture_is_paused()
    {
        using var cancellation = new CancellationTokenSource();
        var ranAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int maintenanceCalls = 0;
        bool captured = false;
        Task polling = Task.Run(() => Program.Poll(
            pauseControl: null, startPaused: true, pollInterval: TimeSpan.FromMinutes(1),
            captureWindow: _ => captured = true, endSession: () => { }, cancellation.Token,
            runMaintenance: () =>
            {
                if (++maintenanceCalls == 1)
                {
                    return TimeSpan.FromMilliseconds(20);
                }
                ranAgain.TrySetResult();
                return TimeSpan.FromHours(1);
            }));

        try
        {
            await ranAgain.Task.WaitAsync(TestTimeout);
        }
        finally
        {
            cancellation.Cancel();
            await polling.WaitAsync(TestTimeout);
        }
        Assert.That(captured, Is.False);
    }
}
