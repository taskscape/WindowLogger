# WindowLogger reliability findings

## Fixes for the ten findings from the review of `b4298a3`

### P2 · Fixed · Restart recovery discarded confirmed activity after a backward clock change

Recovery closes an interrupted session at its confirmed checkpoint or latest stored activity, whichever is later. The wall-clock cap applies only when estimating an end without a checkpoint. [Recovery calculation](WindowLogger.Shared/Activity/ActivityDatabase.cs#L408)

A regression recovered a 09:30 UTC checkpoint after a restart at 09:10 UTC. Both the timeline and workbook retained all 30 confirmed minutes. [Rollback regression](WindowLogger.Tests/ActivitySnapshotTests.cs#L119)

### P2 · Fixed · CLI replacement left a running collector attached to a deleted session

On Windows, CLI import acquires the collector reservation and an exclusive lease beside the destination database before changing history. The file lease applies across Windows sessions. The tray holds both locks while it imports in-process or clears the database. [CLI import](WindowAnalyser/Program.cs#L89) · [Database lease](WindowLogger.Shared/Activity/CollectorInstance.cs#L25) · [Tray history changes](WindowLoggerTray/TrayController.cs#L511)

Separate CLI cases held the named reservation and the file lease. Both rejected replacement, preserved the existing rows, and allowed the live session checkpoint to advance. Replacement succeeded after release. The file-lease case used a separate analyser process with the named reservation available. [Replacement regression](WindowLogger.Tests/AnalyserCliTests.cs#L182)

### P2 · Fixed · Appending overlapping backups silently dropped time from reports

The default import checks existing and incoming activity spans inside the insertion transaction. A conflict rolls back the incoming rows. Shared boundary timestamps are also rejected because timestamp and row-ID ordering can place one session's end after another session's start. [Overlap validation](WindowLogger.Shared/Activity/ActivityDatabase.cs#L261)

CLI cases rejected a partial overlap and a shared boundary and verified the original history in both cases. Disjoint appends succeeded for sessions earlier and later than the existing history. [Append regressions](WindowLogger.Tests/AnalyserCliTests.cs#L222)

### P2 · Fixed · A malformed settings file left tracking stopped after the GUI offered defaults

The Control Center shows editable defaults and waits for the user to save them before enabling tracking. Both desktop controllers wait for the collector's ready signal and surface its startup error if it exits early. The collector loads settings before opening or migrating the history database. [Control Center recovery](WindowLoggerConfigGui/MainWindow.xaml.cs#L167) · [Desktop startup handshake](WindowLogger.Shared/Activity/CollectorStartup.cs#L39) · [Collector startup](WindowLogger/Program.cs#L50)

A Windows process test launched the collector via the desktop handshake with malformed JSON. The caller received the settings error, the child exited with code 2, the settings remained intact, and no database or collector registration was created. Control Center button behavior was checked in source. [Startup regression](WindowLogger.Tests/CollectorStartupTests.cs#L10)

### P2 · Fixed · An unattended collector exited successfully when standard input closed

Redirected standard input leaves the collector waiting for cancellation. At an interactive console, Enter still stops it and end-of-file leaves it waiting. A controller can still signal its stop event. [Shutdown wait](WindowLogger/Program.cs#L155)

A Windows process test closed standard input before startup completed and verified that the collector became ready and stayed running. A separate test supplied Enter and end-of-file to the console wait function and verified the cancellation path. [Unattended regression](WindowLogger.Tests/CollectorStartupTests.cs#L48) · [Console regression](WindowLogger.Tests/CollectorStartupTests.cs#L94)

### P2 · Fixed · The tray could forcibly stop a collector from another copy

The collector registers its normalized database path within its Windows session. Both controllers use that registration for external status. Stop controls and the forced-stop fallback use only the child process the controller launched. [Registration](WindowLogger.Shared/Activity/CollectorInstance.cs#L41) · [Tray stop guard](WindowLoggerTray/TrayController.cs#L192) · [Control Center stop guard](WindowLoggerConfigGui/MainWindow.xaml.cs#L408)

A real child registered its own database through startup, left a different path unregistered, and released its registration on exit. Source inspection verified both desktop Stop actions use the owned child handle. [Registration regression](WindowLogger.Tests/CollectorStartupTests.cs#L48)

### P2 · Fixed · A busy monthly timeline could freeze the Control Center

The Control Center reads, classifies, and filters analytics on a worker. It debounces filter changes, reuses results for unchanged rules, and cancels superseded requests. The renderer selects a representative short interval per display column while the snapshot retains every interval for totals and selection. [Background refresh](WindowLoggerConfigGui/MainWindow.xaml.cs#L648) · [Snapshot reuse](WindowLoggerConfigGui/DashboardDataSource.cs#L17) · [Visual sampling](WindowLoggerConfigGui/TimelineRenderer.cs#L115)

Tests verified cached filtering, rule-change invalidation, cancellation, and the number of WPF bars in a dense timeline. A separate Windows benchmark loaded 25,000 synthetic intervals and preserved all 25,000 minutes. The worker completed in about 2.2 seconds while a dispatcher timer fired 67 times. The three 1,200-unit canvases created 1,011 bars and rendered in about 0.3 seconds. A cached search took about 2 milliseconds on the review machine. [Snapshot regressions](WindowLogger.Tests/DashboardDataSourceTests.cs#L9) · [Renderer regression](WindowLogger.Tests/TimelineRendererTests.cs#L149)

### P3 · Fixed · A transient executable lookup failure kept a window classified as unknown

Capture retries unresolved executable names at five-second intervals. A successful retry records the resolved identity even if the foreground window, caption, and activity status are unchanged. [Lookup and transitions](WindowLogger/WindowCaptureState.cs#L19)

A regression forced the initial lookup to fail, then verified the retry recorded `Editor.exe` for the same window and subsequent polls reused it. [Executable retry regression](WindowLogger.Tests/WindowCaptureStateTests.cs#L10)

### P3 · Fixed · The tray could not create another report while its previous report was open

The tray and Control Center share the same unique workbook naming function. Each request writes a separate file in the configured report folder. [Tray report path](WindowLoggerTray/TrayController.cs#L268) · [Shared report naming](WindowLogger.Shared/IO/ReportFile.cs#L5)

A Windows CLI test held the first workbook open without delete sharing, wrote a second report using the same request timestamp, and opened it to verify the activity total. [Open workbook regression](WindowLogger.Tests/AnalyserCliTests.cs#L257)

### P3 · Fixed · An interrupted rules save could truncate the configuration file

**Save** and **Save As** now stage the complete rules JSON beside the destination and atomically replace it. [Rules save](WindowLoggerConfigGui/MainWindow.xaml.cs#L1463) · [Rules JSON writer](WindowLogger.Shared/ConfigurationModels.cs#L110)

A regression prevented publication after staging began. The previous configuration remained readable, the staging file was cleaned up, and a later save succeeded. [Interrupted publication regression](WindowLogger.Tests/ConfigurationLoaderTests.cs#L9)

### Release build and tests

The Windows Release solution build completed with zero warnings and zero errors. All 96 tests passed, including 16 new regression cases. Roslyn reported zero compiler or analyzer warnings and errors across the six projects.

## Review of `1a20e29`

All eight findings from the review of commit `1a20e29` are fixed.

### P1 · Fixed · CSV export could damage the source database or erase an existing backup

The export rejects the database and its SQLite sidecars as destinations. On Windows it keeps the source open without delete sharing during publication, which also protects the database when a directory alias resolves to its path. The CSV writer stages output beside the destination and replaces it after the snapshot is fully written. [Export command](WindowAnalyser/Program.cs#L63) · [CSV writer](WindowLogger.Shared/Activity/ActivityCsv.cs#L85) · [File publication](WindowLogger.Shared/IO/AtomicFile.cs#L5)

CLI tests verified that database and sidecar outputs are rejected, a snapshot read failure preserves the previous backup, and a successful export replaces the backup while a writable database connection stays open. A Windows smoke test targeted the source through a directory junction and verified that its file hash stayed the same. [CSV export tests](WindowLogger.Tests/AnalyserCliTests.cs#L51)

### P2 · Fixed · A backward clock correction between collector runs could erase time from reports

After recovering any incomplete session, the collector starts its monotonic clock at the later of current UTC and the newest persisted event. The restarted session stays in order and retains its measured duration. After a rollback, its timestamps can lead wall-clock time for the rest of that run. [Clock initialization](WindowLogger/Program.cs#L63) · [Collector clock](WindowLogger/CollectorClock.cs#L3)

A regression simulated a clock rollback between two ten-minute runs. Both the timeline and workbook accounting recovered the full 20 minutes. [Restart regression](WindowLogger.Tests/ActivitySnapshotTests.cs#L44)

### P2 · Fixed · A titleless foreground window could leave time attributed to the previous app

Foreground capture resolves the process independently of its caption, and executable-only mode skips the caption lookup. An active poll with no usable foreground window records an unknown activity transition and closes the previous app's interval. [Foreground lookup](WindowLogger/Program.cs#L305) · [Capture state](WindowLogger/WindowCaptureState.cs#L8)

Capture tests verified that a titleless foreground window changes the recorded executable in both privacy modes and that repeated unavailable polls record one transition until a known window returns. [Capture tests](WindowLogger.Tests/WindowCaptureStateTests.cs#L28)

### P2 · Fixed · Tray import and clear could proceed after a failed collector stop

The tray checks the exit result before changing history and retains the process handles if the stop fails. Import and clear share the collector's named Windows reservation across the history change, excluding another collector start in the same Windows session. The tray restores the previous running or paused state after a completed stop, including when the history change fails. [Tray stop](WindowLoggerTray/TrayController.cs#L190) · [History change](WindowLoggerTray/TrayController.cs#L504) · [Collector reservation](WindowLogger.Shared/Activity/CollectorInstance.cs#L10)

Regression tests verified that a stop timeout and a missing reservation both prevent history changes. A test also verified that the reservation stays held across asynchronous work and is released on failure. In a Windows smoke test, a separate collector process honored the reservation before opening its database. [Tray history tests](WindowLogger.Tests/TrayHistoryTests.cs#L8)

### P2 · Fixed · Moving an application rule silently discarded pending field edits

Both move commands commit the selected rule's fields before reordering and reloading the editor. WPF tests edited a name and include pattern, moved the rule in each direction, and verified the edited fields and new order in the saved file. [Rule move](WindowLoggerConfigGui/MainWindow.xaml.cs#L1586) · [WPF regression](WindowLogger.Tests/ConfigurationDraftUpdaterTests.cs#L47)

### P2 · Fixed · The Excel Windows sheet merged distinct titles that shared a suffix

The daily Windows sheet groups by the full captured title, date, and status. A CLI workbook test verified that two titles with the same suffix, separated by a hyphen and an em dash, each produce their own ten-minute row. [Report aggregation](WindowAnalyser/AnalysisEngine.cs#L101) · [Workbook regression](WindowLogger.Tests/AnalyserCliTests.cs#L134)

### P3 · Fixed · Overlapping report requests could write the same workbook

Each Control Center request receives a unique timestamped path. The analyser publishes the workbook once the staged file is complete. A regression ran two analyser processes for requests with the same timestamp and opened both finished workbooks. [Report paths](WindowLoggerConfigGui/MainWindow.xaml.cs#L1025) · [Workbook publication](WindowAnalyser/WorkbookReportWriter.cs#L8) · [Concurrent report regression](WindowLogger.Tests/AnalyserCliTests.cs#L134)

### P3 · Fixed · A continuously running collector accumulated records past the retention limit

The collector prunes at startup and once an hour afterward when retention is enabled. The poll loop wakes for maintenance while capture is paused, and pruning retries after one minute if it fails. Tests verified expiration without a database restart, retry after a transient failure, and maintenance wakeups without capturing a window while paused. [Retention scheduler](WindowLogger/ActivityRetention.cs#L3) · [Poll loop](WindowLogger/Program.cs#L157) · [Retention regressions](WindowLogger.Tests/ActivitySnapshotTests.cs#L182) · [Paused maintenance regression](WindowLogger.Tests/CollectorPauseTests.cs#L94)

### Verification

The Release solution build completed with zero warnings and zero errors. All 80 tests passed. Roslyn reported zero compiler or analyzer warnings and errors across all six projects.

## Previous review

All four P1 and all eight P2 findings are fixed. Each entry describes the original behavior, the change, and the verification. The original review covered the collector, SQLite and CSV storage, the analyser, both desktop controllers, and the installer.

### P1 · Data loss or privacy

#### 1. Fixed · A partially invalid CSV can replace all activity history

A replacement import could skip invalid rows and still commit. The strict reader now rejects malformed input inside the replacement transaction so SQLite rolls back any rows already inserted. [Replacement command](WindowAnalyser/Program.cs#L90)

Four regression cases exercise a bad timestamp, an unknown status, a missing column, and an unclosed quote after a valid row. Each preserves the original database contents. A CLI smoke test also confirmed that a mixed-validity replacement exits with code 2 and leaves the original records intact. [CSV replacement tests](WindowLogger.Tests/ActivityDatabaseTests.cs#L101)

#### 2. Fixed · Installing over an existing copy can overwrite saved rules

The installer previously overwrote the editable `appsettings.json` with the bundled copy. It now seeds the default file only when the destination is missing. [Installer file rules](Installer/Installer.iss#L53)

The production installer manifest compiled with Inno Setup. An isolated install using the same file rules seeded the defaults, then an upgrade preserved an edited configuration while updating the regular payload.

#### 3. Fixed · Pause is shown as active before the collector observes it

The controllers previously showed **Paused** as soon as they sent the request. They now show a pending state while the collector finishes any in-flight capture and writes the session end. The acknowledgement enables resume. [Collector acknowledgement](WindowLogger/Program.cs#L180) · [Control Center status](WindowLoggerConfigGui/MainWindow.xaml.cs#L457) · [Tray controls](WindowLoggerTray/TrayController.cs#L543)

Tests held a capture and then the session close open to verify that pause stays pending and an early resume is rejected. They also confirmed that resume wakes a collector configured with a one-minute polling interval and that starting paused captures no window. The desktop status wiring was checked in source. [Pause and resume test](WindowLogger.Tests/CollectorPauseTests.cs#L10) · [Paused startup test](WindowLogger.Tests/CollectorPauseTests.cs#L68)

#### 4. Fixed · Disabling title storage can leave an external collector recording titles

The Control Center previously reported a successful save while a collector it did not own could keep recording titles. It now restarts collectors it owns and explains that externally started collectors keep their current title-storage setting until they restart. [Settings restart and notice](WindowLoggerConfigGui/MainWindow.xaml.cs#L235)

Source inspection verified the owned and external branches and confirmed that the collector reads the saved setting at startup. The settings round-trip test covers persistence of the title-storage preference. [Collector settings load](WindowLogger/Program.cs#L61) · [Settings test](WindowLogger.Tests/UserSettingsTests.cs#L8)

### P2 · Incorrect tracking, reports, or controls

#### 5. Fixed · A backward clock change can reorder events and corrupt totals

Local wall-clock timestamps previously allowed events in the repeated hour to sort out of order. The collector now anchors timestamps to UTC and derives subsequent timestamps from elapsed time. SQLite orders by UTC and reports calculate elapsed time in UTC, then group results by local date. Legacy timestamps are interpreted in the computer's local time zone during migration. [Capture clock](WindowLogger/Program.cs#L226) · [Interval calculation](WindowAnalyser/AnalysisEngine.cs#L81)

A fall-back regression confirmed the original event order and 40 elapsed minutes in both the timeline and workbook. A migration test verified that a legacy database can be read before migration and retains its local timestamps afterward. [Fall-back test](WindowLogger.Tests/ActivitySnapshotTests.cs#L26) · [Migration test](WindowLogger.Tests/ActivitySnapshotTests.cs#L44)

#### 6. Fixed · The timeline and workbook disagree on sessions that lack an end marker

The timeline previously extended the final usage event to the range end while the workbook omitted the tail. Both views now use the same snapshot and count through the latest confirmed checkpoint. Crash recovery uses the recorded checkpoint when available. [Snapshot](WindowLogger.Shared/Activity/ActivityDatabase.cs#L159) · [Crash recovery](WindowLogger.Shared/Activity/ActivityDatabase.cs#L296)

A synthetic open session reported 120 minutes in both views. The regression checked the end timestamp inserted during recovery and confirmed that the workbook total stayed at 120 minutes. A separate test confirmed both views report zero inferred minutes without a checkpoint and verified that the restored snapshot was already closed. [Checkpoint test](WindowLogger.Tests/ActivitySnapshotTests.cs#L75) · [Unconfirmed session test](WindowLogger.Tests/ActivitySnapshotTests.cs#L92)

#### 7. Fixed · A failed append can make the collector skip a transition permanently

The collector previously updated its cached state before writing the event. It now retains the pending transition and its original timestamp, retries the write before recording another transition, and updates the cached state after the append succeeds. [Capture state](WindowLogger/WindowCaptureState.cs#L3)

A regression injected a write failure and verified that the original transition was retried in order at its original timestamp. Another verified that a missing foreground window leaves the idle-to-active transition eligible for the next poll. [Failed write test](WindowLogger.Tests/WindowCaptureStateTests.cs#L10) · [Missing foreground test](WindowLogger.Tests/WindowCaptureStateTests.cs#L28)

#### 8. Fixed · Overlapping stop and settings actions can lose control of a restarted collector

The Control Center previously allowed overlapping stop and settings actions to clear shared process handles. It now guards tracking actions during a stop or settings restart and clears handles only for the process whose exit it awaited. Closing the Control Center also blocks a pending restart. [Stop and handle ownership](WindowLoggerConfigGui/MainWindow.xaml.cs#L392)

Source inspection traced the start, stop, settings save, and window-close paths through the guards and the process identity check. [Settings restart](WindowLoggerConfigGui/MainWindow.xaml.cs#L235) · [Window close](WindowLoggerConfigGui/MainWindow.xaml.cs#L1992)

#### 9. Fixed · Retention pruning can erase time inside the retained window

Pruning previously deleted the usage event that established the state at the cutoff. It now preserves the state of an interval that crosses the cutoff inside the pruning transaction and keeps the open session linked to its checkpoint. [Retention transaction](WindowLogger.Shared/Activity/ActivityDatabase.cs#L267)

Tests for open and closed sessions verified that pruning twice preserves the 30 minutes after the cutoff in both views. A separate test verified that a later checkpoint can extend a retained open interval. [Cutoff tests](WindowLogger.Tests/ActivitySnapshotTests.cs#L125) · [Later checkpoint test](WindowLogger.Tests/ActivitySnapshotTests.cs#L108)

#### 10. Fixed · Excel reports can silently use different rules from the Control Center

The analyser previously loaded the configuration beside its own executable even when the Control Center used another file. The Control Center now sends a snapshot of its loaded rules, and the CLI accepts an explicit configuration file or JSON on standard input. [Control Center report request](WindowLoggerConfigGui/MainWindow.xaml.cs#L977) · [Analyser configuration](WindowAnalyser/Program.cs#L35)

CLI regression cases generated Excel workbooks from both configuration inputs and checked the expected classification in the workbook. A standalone CLI smoke test also generated a workbook with an explicitly selected rules file. The Control Center handoff was checked in source. [Workbook tests](WindowLogger.Tests/AnalyserCliTests.cs#L13)

#### 11. Fixed · CSV export discards subsecond activity

CSV export previously rounded timestamps down to whole seconds. It now writes UTC timestamps with fractional seconds, and the reader still accepts legacy local timestamps. [CSV writer and parser](WindowLogger.Shared/Activity/ActivityCsv.cs#L93)

The round-trip regression verified that every timestamp tick and the subsecond intervals survive export and import. The existing CSV reader test exercises the legacy whole-second format. [Precision test](WindowLogger.Tests/ActivitySnapshotTests.cs#L181) · [Legacy CSV test](WindowLogger.Tests/CsvLogReaderTests.cs#L8)

#### 12. Fixed · Ranged CSV exports can omit activity spanning the range

A ranged export previously returned only event rows inside the requested bounds, so it could miss an unchanged window across the entire range. It now carries the preceding state into the range and closes any interval that reaches the upper bound. [Export command](WindowAnalyser/Program.cs#L73) · [Clipped snapshot](WindowLogger.Shared/Activity/ActivityDatabase.cs#L159)

A regression exported the middle hour of a two-hour span with no events inside the range and recovered all 60 minutes from the CSV. Another verified that the export leaves a gap before a new session. A standalone CLI smoke test also checked the exact start and end records in the clipped export. [Spanning interval test](WindowLogger.Tests/ActivitySnapshotTests.cs#L155) · [Session gap test](WindowLogger.Tests/ActivitySnapshotTests.cs#L172)

### Final verification

The Release solution build completed with zero warnings and zero errors. All 63 tests passed, including 20 regression cases added during the P1 and P2 fixes.
