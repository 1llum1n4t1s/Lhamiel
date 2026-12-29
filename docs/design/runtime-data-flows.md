# Runtime data flows

## Launch and operation dispatch

1. `Program` performs Velopack startup handling and starts Avalonia.
2. Normal launches acquire the single-instance mutex in `App`; later normal processes forward arguments through `IpcService` and exit. Internal compression and extraction workers skip this handoff.
3. UI drag-and-drop enters through `MainWindowViewModel.ProcessDroppedPathsAsync`; CLI, shortcut, and file-association launches enter through `App.ProcessCommandLineFiles`. `--extract` forces extraction (including self-extracting `.exe` archives), `--compress` forces compression, and a route flag without paths opens the normal main window.
4. Every archive entry, including automatic icon/shortcut launches, CLI, shell commands, IPC, and UI drops, dispatches to `CompressionWorkerLauncher` before `ArchiveOperationGate`. Mixed automatic CLI input preserves individual extraction semantics when separate compression is configured; a mixed UI drop keeps its existing compression semantics. Extraction splits the accepted archive list into independent processes, bounded by `IoBoundParallelism` within each request; later requests have independent workers.
5. Workers receive a settings snapshot. See [worker requests and lifecycle](workflow.md).
6. Process-local native gates and cross-process output gates permit safe concurrency. See [concurrency architecture](architecture.md).

## Extraction

Output is fully validated in staging before the final move and MotW propagation. See [extraction safety](security.md).

For compressed TAR names (`.tar.gz`, `.tgz` and the like), only the outer stream is first expanded into a temporary directory; if it holds a TAR, that TAR becomes the extraction input, so one operation yields the files. It is renamed after the original archive to keep output-folder naming unchanged, at the cost of temporary space for the intermediate TAR.

## Compression

One filtered scan feeds capacity checks and creation; private staging is then committed. See [compression flow](compression-flow.md).

## Settings and secrets

Operations flush pending UI changes and use snapshots; remembered passwords use DPAPI. See [settings and secrets](configuration.md).

## Update application

`--update-check` downloads without the UI mutex, so the UI can start meanwhile. `SetAutoApplyOnStartup(false)` prevents Update.exe from force-terminating install-folder processes at startup. The silent path takes the mutex just before applying and skips if a UI or worker runs; the next silent update or update-screen action applies it, not the next launch. The update screen instead waits after downloading until no worker or other instance runs, and closing the screen cancels the wait. Before the final idle check, both paths close `UpdateApplyGate`, a session-local named event; every compression or extraction launcher waits for it, and then for a running `Update.exe`, before writing its request (at most 2 minutes). A launcher that slipped in before the gate closed is caught by the recheck, so no operation is terminated halfway; one accepted after that is terminated before it touches any file and must be repeated. Applying exits the process immediately, so a UI launched during the swap is not blocked and may be terminated. Velopack resets every existing shortcut icon to the main executable at the end of each update, so the silent path restarts the app with `--restore-shortcut-icons`, which reapplies the selected icon without UI and exits. Shortcuts that cannot be written are retried briefly; if any per-user shortcut still fails, the pending marker stays and the next `--update-check` or normal launch retries.

## Support intake

1. The version tab opens `SupportDialog` with the active locale.
2. The dialog validates the ticket and requests an email verification code through `SupportSubmissionSession`.
3. A verified code and ticket payload are submitted to `support.kagayoi.com`; the returned reference is shown to the user.
4. SDK resolution and lockfile isolation follow the [shared support SDK design](adopted-design-decisions-and-trade-offs.md#shared-support-sdk-with-two-resolution-modes).
