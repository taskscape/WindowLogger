namespace WindowLogger.Tests;

public sealed class WindowCaptureStateTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly WindowInfo Editor = new("Editor", 1);
    private static readonly WindowInfo Browser = new("Browser", 2);

    [Test]
    public void A_failed_write_is_retried_at_its_original_time_before_the_next_window()
    {
        var capture = new WindowCaptureState();
        var writes = new List<(DateTime Timestamp, string Title)>();
        static string Executable(uint id) => $"{id}.exe";
        void Write(DateTime time, string title, string executable, string status) => writes.Add((time, title));

        capture.Observe(Start, false, Editor, Executable, Write);
        DateTime transition = Start.AddSeconds(1);
        Assert.Throws<IOException>(() => capture.Observe(transition, false, Browser, Executable,
            (_, _, _, _) => throw new IOException("Temporary write failure.")));
        capture.Observe(Start.AddSeconds(2), false, Editor, Executable, Write);
        capture.Observe(Start.AddSeconds(3), false, Editor, Executable, Write);

        Assert.That(writes, Is.EqualTo(new[] { (Start, "Editor"), (transition, "Browser"), (Start.AddSeconds(2), "Editor") }));
    }

    [Test]
    public void A_missing_foreground_window_does_not_consume_the_idle_to_active_transition()
    {
        var capture = new WindowCaptureState();
        var statuses = new List<string>();
        static string Executable(uint _) => "editor.exe";
        void Write(DateTime time, string title, string executable, string status) => statuses.Add(status);

        capture.Observe(Start, false, Editor, Executable, Write);
        capture.Observe(Start.AddSeconds(1), true, null, Executable, Write);
        Assert.That(capture.Observe(Start.AddSeconds(2), false, null, Executable, Write), Is.False);
        capture.Observe(Start.AddSeconds(3), false, Editor, Executable, Write);

        Assert.That(statuses, Is.EqualTo(new[] { "Active", "Inactive", "Active" }));
    }
}
