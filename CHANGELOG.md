# Changelog

This project follows [Semantic Versioning](https://semver.org/).

## Unreleased

### Changed

- Publish .NET 10 Native AOT ZIP packages for Linux x64 and arm64, macOS arm64, and Windows x64 and arm64.
- Generate JSON serialization metadata for both state journals and bind file logging settings at compile time.

- Added `IRemoteFs` + `IoGuard` abandon-on-timeout wrapper with half-open single-probe circuit breaking (`TryAcquireProbe`) and per-endpoint abandoned I/O cap (`maxAbandonedPerEndpoint`).
- Replaced all in-worker sleep/retry loops (transfer, source deletion, trash move, and `StableSize` readiness checks) with single-attempt work items and off-worker delayed requeue (`RequestCopyAfter`).
- Added reconciliation watchdog with heartbeat, hard timeout (`reconcileHardTimeoutMs`), and epoch fencing so hung network enumerations auto-recover.
- Replaced startup recursive staging-file scan and legacy probe cleanup with `ActiveTmpRegistry` tracking, reconciliation piggyback orphan `.tmp` reclamation, and bounded best-effort cleanup on stop.
- Removed `StartupInventoryReporter` and moved initial-scan skip seeding off the startup lock so `StartAsync` and hot-reload remain non-blocking.
- Bypassed `ResolvedTargetPathCache` and per-file `FileInfo` lookups for static templates, removed `ObserveSourceVersion` steady-state scheduler entries, and added zero-I/O watcher dispatching with per-path event coalescing (`coalesceMs`).
- Added `watcher: auto|on|off` (detecting Windows UNC/mapped network drives and Linux `/proc/mounts` `cifs`/`smb3`/`nfs`/`nfs4`) to automatically fall back to 15s reconciliation polling on network sources.
- Limit filesystem operations before dispatch and retain ownership of streams, buffers, and destination mutations until stalled I/O returns.
- Restart stalled reconciliation independently of the periodic polling interval, and trigger catch-up when the watcher queue overflows.
- Preserve a target created during staging when overwrite is disabled. Bound the startup wait for the initial-scan journal so files written during normal startup can still sync.

- Removed `Hash` verification mode for performance (legacy `verificationMode: Hash` configs downgrade to `LengthAndTimestamp` with a startup warning); changed `skipInitialScan` default to `true`.
- Target availability is now driven by real operations with exponential backoff; no health probe files are created.
- In-flight copies now use a unique sibling `.tmp` file in the destination directory instead of creating `.filetransfer-staging` directories.
- Delete handling keeps existing target files in place by default. `.trash` backups now require `backupDeletedTargetsToTrash: true`.
- `skipInitialScan` now writes a persistent per-rule initial-scan skip journal under `paths.stateDir/<ruleId>/initial-scan-skipped-files.journal`. Those files remain skipped until the journal is deleted, even if `skipInitialScan` is later set to `false`.
- State files are now organized under per-rule subdirectories to keep rule-level state isolated and easier to manage.
- Public README files and example YAML documents were updated to describe the new delete and transient-file behavior plus the per-rule initial-scan skip journal.

## 1.0.0 - 2026-06-03

### Added

- YAML-only configuration.
- Multi-rule file transfer engine.
- Multiple source roots per rule.
- `FirstAvailable` and `AllHealthyTargets` target modes.
- `StableSize`, `RenameOnly`, and `DoneFile` readiness modes.
- `LengthAndTimestamp` and `Hash` verification modes.
- Per-path Latest-Wins scheduling.
- Reconciliation scan for missed events, missing targets, and stale targets.
- Memory LRU + append-only journal dynamic path cache.
- Configurable runtime state/log directories.
- `--config`, `--validate`, `--version`, and `--help` command-line options.
- Localized runtime logs: English, Japanese, and Traditional Chinese.
- Windows Service and Linux systemd deployment documentation.
- GitHub Actions CI and release workflows.
