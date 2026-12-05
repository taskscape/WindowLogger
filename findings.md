# WindowLogger reliability findings

All four P1 and all eight P2 findings are fixed. Each entry describes the original behavior, the change, and the verification. The original review covered the collector, SQLite and CSV storage, the analyser, both desktop controllers, and the installer.

## P1 · Data loss or privacy

### 1. Fixed · A partially invalid CSV can replace all activity history

A replacement import could skip invalid rows and still commit. The strict reader now rejects malformed input inside the replacement transaction so SQLite rolls back any rows already inserted. [Replacement command](WindowAnalyser/Program.cs#L90)

Four regression cases exercise a bad timestamp, an unknown status, a missing column, and an unclosed quote after a valid row. Each preserves the original database contents. A CLI smoke test also confirmed that a mixed-validity replacement exits with code 2 and leaves the original records intact. [CSV replacement tests](WindowLogger.Tests/ActivityDatabaseTests.cs#L101)

### 2. Fixed · Installing over an existing copy can overwrite saved rules

The installer previously overwrote the editable `appsettings.json` with the bundled copy. It now seeds the default file only when the destination is missing. [Installer file rules](Installer/Installer.iss#L53)

The production installer manifest compiled with Inno Setup. An isolated install using the same file rules seeded the defaults, then an upgrade preserved an edited configuration while updating the regular payload.

### 3. Fixed · Pause is shown as active before the collector observes it

The controllers previously showed **Paused** as soon as they sent the request. They now show a pending state while the collector finishes any in-flight capture and writes the session end. The acknowledgement enables resume. [Collector acknowledgement](WindowLogger/Program.cs#L180) · [Control Center status](WindowLoggerConfigGui/MainWindow.xaml.cs#L457) · [Tray controls](WindowLoggerTray/TrayController.cs#L543)

Tests held a capture and then the session close open to verify that pause stays pending and an early resume is rejected. They also confirmed that resume wakes a collector configured with a one-minute polling interval and that starting paused captures no window. The desktop status wiring was checked in source. [Pause and resume test](WindowLogger.Tests/CollectorPauseTests.cs#L10) · [Paused startup test](WindowLogger.Tests/CollectorPauseTests.cs#L68)

### 4. Fixed · Disabling title storage can leave an external collector recording titles

The Control Center previously reported a successful save while a collector it did not own could keep recording titles. It now restarts collectors it owns and explains that externally started collectors keep their current title-storage setting until they restart. [Settings restart and notice](WindowLoggerConfigGui/MainWindow.xaml.cs#L235)

Source inspection verified the owned and external branches and confirmed that the collector reads the saved setting at startup. The settings round-trip test covers persistence of the title-storage preference. [Collector settings load](WindowLogger/Program.cs#L61) · [Settings test](WindowLogger.Tests/UserSettingsTests.cs#L8)

## P2 · Incorrect tracking, reports, or controls

### 5. Fixed · A backward clock change can reorder events and corrupt totals

Local wall-clock timestamps previously allowed events in the repeated hour to sort out of order. The collector now anchors timestamps to UTC and derives subsequent timestamps from elapsed time. SQLite orders by UTC and reports calculate elapsed time in UTC, then group results by local date. Legacy timestamps are interpreted in the computer's local time zone during migration. [Capture clock](WindowLogger/Program.cs#L226) · [Interval calculation](WindowAnalyser/AnalysisEngine.cs#L81)

A fall-back regression confirmed the original event order and 40 elapsed minutes in both the timeline and workbook. A migration test verified that a legacy database can be read before migration and retains its local timestamps afterward. [Fall-back test](WindowLogger.Tests/ActivitySnapshotTests.cs#L26) · [Migration test](WindowLogger.Tests/ActivitySnapshotTests.cs#L44)

### 6. Fixed · The timeline and workbook disagree on sessions that lack an end marker

The timeline previously extended the final usage event to the range end while the workbook omitted the tail. Both views now use the same snapshot and count through the latest confirmed checkpoint. Crash recovery uses the recorded checkpoint when available. [Snapshot](WindowLogger.Shared/Activity/ActivityDatabase.cs#L159) · [Crash recovery](WindowLogger.Shared/Activity/ActivityDatabase.cs#L296)

A synthetic open session reported 120 minutes in both views. The regression checked the end timestamp inserted during recovery and confirmed that the workbook total stayed at 120 minutes. A separate test confirmed both views report zero inferred minutes without a checkpoint and verified that the restored snapshot was already closed. [Checkpoint test](WindowLogger.Tests/ActivitySnapshotTests.cs#L75) · [Unconfirmed session test](WindowLogger.Tests/ActivitySnapshotTests.cs#L92)

### 7. Fixed · A failed append can make the collector skip a transition permanently

The collector previously updated its cached state before writing the event. It now retains the pending transition and its original timestamp, retries the write before recording another transition, and updates the cached state after the append succeeds. [Capture state](WindowLogger/WindowCaptureState.cs#L3)

A regression injected a write failure and verified that the original transition was retried in order at its original timestamp. Another verified that a missing foreground window leaves the idle-to-active transition eligible for the next poll. [Failed write test](WindowLogger.Tests/WindowCaptureStateTests.cs#L10) · [Missing foreground test](WindowLogger.Tests/WindowCaptureStateTests.cs#L28)

### 8. Fixed · Overlapping stop and settings actions can lose control of a restarted collector

The Control Center previously allowed overlapping stop and settings actions to clear shared process handles. It now guards tracking actions during a stop or settings restart and clears handles only for the process whose exit it awaited. Closing the Control Center also blocks a pending restart. [Stop and handle ownership](WindowLoggerConfigGui/MainWindow.xaml.cs#L392)

Source inspection traced the start, stop, settings save, and window-close paths through the guards and the process identity check. [Settings restart](WindowLoggerConfigGui/MainWindow.xaml.cs#L235) · [Window close](WindowLoggerConfigGui/MainWindow.xaml.cs#L1992)

### 9. Fixed · Retention pruning can erase time inside the retained window

Pruning previously deleted the usage event that established the state at the cutoff. It now preserves the state of an interval that crosses the cutoff inside the pruning transaction and keeps the open session linked to its checkpoint. [Retention transaction](WindowLogger.Shared/Activity/ActivityDatabase.cs#L267)

Tests for open and closed sessions verified that pruning twice preserves the 30 minutes after the cutoff in both views. A separate test verified that a later checkpoint can extend a retained open interval. [Cutoff tests](WindowLogger.Tests/ActivitySnapshotTests.cs#L125) · [Later checkpoint test](WindowLogger.Tests/ActivitySnapshotTests.cs#L108)

### 10. Fixed · Excel reports can silently use different rules from the Control Center

The analyser previously loaded the configuration beside its own executable even when the Control Center used another file. The Control Center now sends a snapshot of its loaded rules, and the CLI accepts an explicit configuration file or JSON on standard input. [Control Center report request](WindowLoggerConfigGui/MainWindow.xaml.cs#L977) · [Analyser configuration](WindowAnalyser/Program.cs#L35)

CLI regression cases generated Excel workbooks from both configuration inputs and checked the expected classification in the workbook. A standalone CLI smoke test also generated a workbook with an explicitly selected rules file. The Control Center handoff was checked in source. [Workbook tests](WindowLogger.Tests/AnalyserCliTests.cs#L13)

### 11. Fixed · CSV export discards subsecond activity

CSV export previously rounded timestamps down to whole seconds. It now writes UTC timestamps with fractional seconds, and the reader still accepts legacy local timestamps. [CSV writer and parser](WindowLogger.Shared/Activity/ActivityCsv.cs#L93)

The round-trip regression verified that every timestamp tick and the subsecond intervals survive export and import. The existing CSV reader test exercises the legacy whole-second format. [Precision test](WindowLogger.Tests/ActivitySnapshotTests.cs#L181) · [Legacy CSV test](WindowLogger.Tests/CsvLogReaderTests.cs#L8)

### 12. Fixed · Ranged CSV exports can omit activity spanning the range

A ranged export previously returned only event rows inside the requested bounds, so it could miss an unchanged window across the entire range. It now carries the preceding state into the range and closes any interval that reaches the upper bound. [Export command](WindowAnalyser/Program.cs#L73) · [Clipped snapshot](WindowLogger.Shared/Activity/ActivityDatabase.cs#L159)

A regression exported the middle hour of a two-hour span with no events inside the range and recovered all 60 minutes from the CSV. Another verified that the export leaves a gap before a new session. A standalone CLI smoke test also checked the exact start and end records in the clipped export. [Spanning interval test](WindowLogger.Tests/ActivitySnapshotTests.cs#L155) · [Session gap test](WindowLogger.Tests/ActivitySnapshotTests.cs#L172)

## Final verification

The Release solution build completed with zero warnings and zero errors. All 63 tests passed, including 20 regression cases added during the P1 and P2 fixes.
