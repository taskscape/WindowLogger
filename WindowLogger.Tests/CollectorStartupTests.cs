using System.Diagnostics;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Settings;

namespace WindowLogger.Tests;

public sealed class CollectorStartupTests
{
    [Test]
    public async Task Desktop_launch_reports_bad_settings_before_opening_the_database()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-bad-settings-").FullName;
        try
        {
            string database = Path.Combine(directory, "history.db");
            string settings = Path.Combine(directory, "settings.json");
            File.WriteAllText(settings, "{ malformed");
            string stopName = $@"Local\WindowLogger-TestStop-{Guid.NewGuid():N}";
            using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
            using var pause = CollectorPauseControl.Create(startPaused: true);
            using var startup = new CollectorStartup();
            using var process = Process.Start(startup.CreateStartInfo(CollectorExecutable, database, settings, stopName, pause.Name))!;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.WaitAsync(process, timeout.Token));
                Assert.Multiple(() =>
                {
                    Assert.That(error?.Message, Does.Contain("Could not load tracking settings"));
                    Assert.That(process.ExitCode, Is.EqualTo(2));
                    Assert.That(File.Exists(database), Is.False);
                    Assert.That(File.ReadAllText(settings), Is.EqualTo("{ malformed"));
                    Assert.That(CollectorInstance.IsDatabaseRegistered(database), Is.False);
                });
            }
            finally
            {
                await KillIfRunningAsync(process);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task An_unattended_collector_survives_eof_and_registers_only_its_database()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-eof-").FullName;
        try
        {
            string database = Path.Combine(directory, "history.db");
            string settings = Path.Combine(directory, "settings.json");
            UserSettingsStore.Save(settings, new UserSettings { StartTrackingPaused = true, RetentionDays = 0 });
            using var startup = new CollectorStartup();
            var startInfo = new ProcessStartInfo(CollectorExecutable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[] { database, "--settings", settings, "--ready-event", startup.EventName })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo)!;
            try
            {
                process.StandardInput.Close();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await startup.WaitAsync(process, timeout.Token);

                Task exited = process.WaitForExitAsync(timeout.Token);
                Assert.That(await Task.WhenAny(exited, Task.Delay(500, timeout.Token)), Is.Not.SameAs(exited));
                Assert.That(CollectorInstance.IsDatabaseRegistered(Path.Combine(directory, "other", "..", "history.db")), Is.True);
                Assert.That(CollectorInstance.IsDatabaseRegistered(Path.Combine(directory, "unrelated.db")), Is.False);
            }
            finally
            {
                await KillIfRunningAsync(process);
            }
            Assert.That(CollectorInstance.IsDatabaseRegistered(database), Is.False);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Interactive_console_shutdown_waits_for_enter_or_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task eof = Task.Run(() => Program.WaitForConsoleShutdown(() =>
        {
            read.SetResult();
            return null;
        }, cancel.Token));
        try
        {
            await read.Task.WaitAsync(timeout.Token);
            Assert.That(eof.IsCompleted, Is.False);
            await Task.Run(() => Program.WaitForConsoleShutdown(() => string.Empty, timeout.Token)).WaitAsync(timeout.Token);
        }
        finally
        {
            cancel.Cancel();
            await eof.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static string CollectorExecutable => Path.Combine(TestContext.CurrentContext.TestDirectory, "WindowLogger.exe");

    private static async Task KillIfRunningAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
        }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
