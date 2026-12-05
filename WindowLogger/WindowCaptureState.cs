namespace WindowLogger;

internal sealed class WindowCaptureState
{
    private Capture? _persisted;
    private Capture? _pending;

    public void Observe(
        DateTime observedAt,
        bool inactive,
        WindowInfo? window,
        Func<uint, string> executableFor,
        Action<DateTime, string, string, string> append)
    {
        Flush(append);
        WindowInfo? current = inactive ? window ?? _persisted?.Window : window;
        if (_persisted is { } previous && previous.Inactive == inactive && previous.Window == current)
        {
            return;
        }

        string executable = current is not { } identified ? "unknown"
            : _persisted is { } last && last.Window?.ProcessId == identified.ProcessId
                ? last.Executable
                : executableFor(identified.ProcessId);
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
