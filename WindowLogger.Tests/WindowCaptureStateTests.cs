namespace WindowLogger.Tests;

public sealed class WindowCaptureStateTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly WindowInfo Editor = new("Editor", 1);
    private static readonly WindowInfo Browser = new("Browser", 2);

    [Test]
    public void A_transient_executable_lookup_is_retried_without_requiring_a_window_change()
    {
        var capture = new WindowCaptureState();
        int lookups = 0;
        var writes = new List<(DateTime At, string Executable)>();
        string Lookup(uint _) => ++lookups == 1 ? "unknown" : "Editor.exe";
        void Write(DateTime at, string title, string executable, string status) => writes.Add((at, executable));

        capture.Observe(Start, false, Editor, Lookup, Write);
        capture.Observe(Start.AddSeconds(1), false, Editor, Lookup, Write);
        capture.Observe(Start.AddSeconds(5), false, Editor, Lookup, Write);
        capture.Observe(Start.AddSeconds(10), false, Editor, Lookup, Write);

        Assert.Multiple(() =>
        {
            Assert.That(lookups, Is.EqualTo(2));
            Assert.That(writes, Is.EqualTo(new[] { (Start, "unknown"), (Start.AddSeconds(5), "Editor.exe") }));
        });
    }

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
    public void A_missing_foreground_window_is_recorded_once_and_does_not_inherit_the_previous_app()
    {
        var capture = new WindowCaptureState();
        var writes = new List<(string Title, string Executable, string Status)>();
        static string Executable(uint _) => "editor.exe";
        void Write(DateTime time, string title, string executable, string status) => writes.Add((title, executable, status));

        capture.Observe(Start, false, Editor, Executable, Write);
        capture.Observe(Start.AddSeconds(1), true, null, Executable, Write);
        capture.Observe(Start.AddSeconds(2), false, null, Executable, Write);
        capture.Observe(Start.AddSeconds(3), false, null, Executable, Write);
        capture.Observe(Start.AddSeconds(4), false, Editor, Executable, Write);

        Assert.That(writes, Is.EqualTo(new[]
        {
            ("Editor", "editor.exe", "Active"), ("Editor", "editor.exe", "Inactive"),
            ("Unknown", "unknown", "Active"), ("Editor", "editor.exe", "Active")
        }));
    }

    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void Titleless_foreground_window_has_the_new_executable_in_both_privacy_modes(bool storeTitles, int expectedTitleReads)
    {
        var capture = new WindowCaptureState();
        var executables = new List<string>();
        static string Executable(uint id) => $"{id}.exe";
        void Write(DateTime time, string title, string executable, string status) => executables.Add(executable);

        int titleReads = 0;
        WindowInfo? titleless = Program.ReadWindow((IntPtr)1, storeTitles, _ => Browser.ProcessId, _ =>
        {
            titleReads++;
            return string.Empty;
        });
        capture.Observe(Start, false, Editor, Executable, Write);
        capture.Observe(Start.AddSeconds(1), false, titleless, Executable, Write);

        Assert.Multiple(() =>
        {
            Assert.That(titleReads, Is.EqualTo(expectedTitleReads));
            Assert.That(titleless?.Title, Is.Empty);
            Assert.That(executables, Is.EqualTo(new[] { "1.exe", "2.exe" }));
        });
    }
}
