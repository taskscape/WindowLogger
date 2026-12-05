using System.Diagnostics;
using System.Runtime.Versioning;

namespace WindowLogger.Shared.Activity;

[SupportedOSPlatform("windows")]
public sealed class CollectorStartup : IDisposable
{
    private readonly EventWaitHandle _ready;
    private string? _error;

    public CollectorStartup()
    {
        EventName = $@"Local\WindowLogger-Ready-{Guid.NewGuid():N}";
        _ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName);
    }

    public string EventName { get; }

    public ProcessStartInfo CreateStartInfo(string executable, string database, string settings, string stopEvent, string pauseEvent)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)
        };
        foreach (string argument in new[]
                 {
                     database, "--settings", settings, "--stop-event", stopEvent,
                     "--pause-event", pauseEvent, "--ready-event", EventName
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }
        return startInfo;
    }

    public async Task WaitAsync(Process process, CancellationToken cancellationToken)
    {
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                Interlocked.CompareExchange(ref _error, args.Data, null);
            }
        };
        process.BeginErrorReadLine();

        TimeSpan timeout = TimeSpan.FromSeconds(45);
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                await process.WaitForExitAsync(cancellationToken);
                throw new InvalidOperationException(_error ?? $"The collector exited with code {process.ExitCode} during startup.");
            }
            if (_ready.WaitOne(0))
            {
                return;
            }
            if (Stopwatch.GetElapsedTime(start) >= timeout)
            {
                throw new TimeoutException("The collector did not finish starting within 45 seconds.");
            }
            await Task.Delay(50, cancellationToken);
        }
    }

    public void Dispose() => _ready.Dispose();
}
