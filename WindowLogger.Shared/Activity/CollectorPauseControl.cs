using System.Runtime.Versioning;

namespace WindowLogger.Shared.Activity;

public enum CollectorPauseState
{
    Tracking,
    Pausing,
    Paused,
    Resuming
}

[SupportedOSPlatform("windows")]
public sealed class CollectorPauseControl : IDisposable
{
    private readonly EventWaitHandle _requested;
    private readonly EventWaitHandle? _acknowledged;
    private readonly EventWaitHandle? _changed;

    private CollectorPauseControl(string name, bool? startPaused)
    {
        Name = name;
        string acknowledgedName = $"{name}-Acknowledged";
        string changedName = $"{name}-Changed";
        _requested = startPaused.HasValue
            ? new EventWaitHandle(startPaused.Value, EventResetMode.ManualReset, name)
            : EventWaitHandle.OpenExisting(name);

        try
        {
            if (startPaused.HasValue)
            {
                _acknowledged = new EventWaitHandle(false, EventResetMode.ManualReset, acknowledgedName);
                _changed = new EventWaitHandle(false, EventResetMode.AutoReset, changedName);
            }
            else
            {
                // Older controllers provide only the request handle.
                EventWaitHandle.TryOpenExisting(acknowledgedName, out _acknowledged);
                EventWaitHandle.TryOpenExisting(changedName, out _changed);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name { get; }
    public bool IsPauseRequested => _requested.WaitOne(0);
    public WaitHandle? ChangeSignal => _changed;

    public CollectorPauseState State => (IsPauseRequested, _acknowledged?.WaitOne(0) == true) switch
    {
        (false, false) => CollectorPauseState.Tracking,
        (true, false) => CollectorPauseState.Pausing,
        (true, true) => CollectorPauseState.Paused,
        (false, true) => CollectorPauseState.Resuming
    };

    public static CollectorPauseControl Create(bool startPaused) =>
        new($@"Local\WindowLogger-Pause-{Guid.NewGuid():N}", startPaused);

    public static CollectorPauseControl Open(string name) => new(name, startPaused: null);

    public bool TryRequestPause(bool paused)
    {
        if (State != (paused ? CollectorPauseState.Tracking : CollectorPauseState.Paused))
        {
            return false;
        }

        if (paused)
        {
            _requested.Set();
        }
        else
        {
            _requested.Reset();
        }
        _changed?.Set();
        return true;
    }

    public void AcknowledgePause() => _acknowledged?.Set();
    public void AcknowledgeResume() => _acknowledged?.Reset();

    public void Dispose()
    {
        _changed?.Dispose();
        _acknowledged?.Dispose();
        _requested.Dispose();
    }
}
