# Shell commands

Before deploying an existing sparse package, `ShellContextMenu` reads the distributed MSIX version and queries the current user's exact package family. The expected external directory includes its trailing separator, matching `EffectiveExternalPath` even for existing DLLs that compare the strings literally. Matching version, effective external path, and a healthy package status allow a visibility-only update without deployment. Missing, stale, or relocated registrations still use the existing deployment path; this does not make first-time registration asynchronous or time-bounded.

## COM and classic verbs

Classic verbs publish `DelegateExecute` with native canonical GUIDs only after every enabled command's COM class supports the required interfaces; otherwise GUID-based raw verbs remain. See [shell-com-verbs.md](shell-com-verbs.md).

## Modern menu group command

One verb, `LhamielGroupCommand`, owns the menu heading and icon and enumerates Extract and Compress as subcommands. See [modern-menu-group-command.md](modern-menu-group-command.md).

## Selection token handling

The receiver accepts only GUID tokens and fully qualified paths, rejects reparse files and malformed payloads, and consumes the file with `DeleteOnClose`. The native sender removes it if process creation fails; a receiver that never starts or consumes the request can leave it behind. Requests are never split or partially accepted.

## Visibility and removal

Disabling both context-menu commands removes classic verbs and writes zero to the native visibility flags while retaining the sparse MSIX registration. This avoids pending removal while Explorer holds the DLL. Enabling a command registers or updates the package only when the current-registration check above does not match. `0x80073D3C` (`ERROR_BLOCKED_BY_PENDING_PACKAGE_REMOVAL`) rejects deployment rather than reporting a successful deferred update: its failure propagates before classic verbs or visibility flags change, and registration can be retried after logging off and on. Only product uninstall uses `RemoveAll` to remove classic verbs and state, then unregister main packages selected by the exact package family `Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4`.
