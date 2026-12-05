namespace WindowLogger;

internal sealed class WindowCaptureState
{
    private const string UnknownExecutable = "unknown";
    private static readonly TimeSpan ExecutableRetryInterval = TimeSpan.FromSeconds(5);
    private Capture? _persisted;
    private Capture? _pending;
    private DateTime _nextExecutableRetry;

    public void Observe(
        DateTime observedAt,
        bool inactive,
        WindowInfo? window,
        Func<uint, string> executableFor,
        Action<DateTime, string, string, string> append)
    {
        Flush(append);
        WindowInfo? current = inactive ? window ?? _persisted?.Window : window;
        string executable = UnknownExecutable;
        if (current is { } identified)
        {
            bool sameProcess = _persisted?.Window?.ProcessId == identified.ProcessId;
            if (sameProcess && (_persisted!.Executable != UnknownExecutable || observedAt < _nextExecutableRetry))
            {
                executable = _persisted.Executable;
            }
            else
            {
                executable = executableFor(identified.ProcessId);
                _nextExecutableRetry = observedAt + ExecutableRetryInterval;
            }
        }
        if (_persisted is { } previous && previous.Inactive == inactive && previous.Window == current &&
            previous.Executable == executable)
        {
            return;
        }

        _pending = new Capture(observedAt, inactive, current, executable);
        Flush(append);
    }

    public void Flush(Action<DateTime, string, string, string> append)
    {
        if (_pending is not { } capture)
        {
            return;
        }

        append(capture.ObservedAt, capture.Window?.Title ?? "Unknown", capture.Executable,
            capture.Inactive ? "Inactive" : "Active");
        _persisted = capture;
        _pending = null;
    }

    private sealed record Capture(DateTime ObservedAt, bool Inactive, WindowInfo? Window, string Executable);
}

internal readonly record struct WindowInfo(string Title, uint ProcessId);
