internal sealed class FileTransferCoordinator : IDisposable
{
    private sealed class DestinationAlreadyExistsException : Exception;
    private static readonly ConcurrentDictionary<string, byte> InFlightMutations = new(PathKeyComparer.Comparer);

    private readonly ILogger _logger;
    private readonly TargetHealthRegistry _targetHealthRegistry;
    private readonly Func<SyncOptions> _getSyncOptions;
    private readonly Func<PathMapper?> _getPathMapper;
    private readonly InitialScanSkipStateStore _initialScanSkipStateStore;
    private readonly Counter<long> _copiedCounter;
    private readonly Counter<long> _deletedCounter;
    private readonly ResolvedTargetPathCache _resolvedTargets;
    private readonly LatestPathWorkScheduler _scheduler;
    private readonly IRemoteFs _fs;
    private readonly IoGuard _ioGuard;
    private readonly ActiveTmpRegistry _tmpRegistry;
    private readonly IStagingFileCopier _stagingFileCopier;
    private readonly ConcurrentDictionary<string, ReadyProgress> _readyStates = new(PathKeyComparer.Comparer);
    private readonly ConcurrentDictionary<string, CopyAttemptState> _copyAttempts = new(PathKeyComparer.Comparer);
    private readonly ConcurrentDictionary<string, int> _deleteAttempts = new(PathKeyComparer.Comparer);
    private CancellationToken _stopToken;
    private int _disposed;

    public FileTransferCoordinator(
        ILogger logger,
        TargetHealthRegistry targetHealthRegistry,
        Func<SyncOptions> getSyncOptions,
        Func<PathMapper?> getPathMapper,
        Counter<long> copiedCounter,
        Counter<long> deletedCounter,
        ResolvedTargetPathStateStore resolvedTargetPathStateStore,
        InitialScanSkipStateStore initialScanSkipStateStore,
        IStagingFileCopier? stagingFileCopier = null,
        IRemoteFs? remoteFs = null,
        IoGuard? ioGuard = null,
        ActiveTmpRegistry? tmpRegistry = null)
    {
        _logger = logger;
        _targetHealthRegistry = targetHealthRegistry;
        _getSyncOptions = getSyncOptions;
        _getPathMapper = getPathMapper;
        _initialScanSkipStateStore = initialScanSkipStateStore;
        _copiedCounter = copiedCounter;
        _deletedCounter = deletedCounter;
        var initialSettings = getSyncOptions();
        _fs = remoteFs ?? PhysicalFs.Instance;
        _ioGuard = ioGuard ?? new IoGuard(targetHealthRegistry, getSyncOptions, logger);
        _tmpRegistry = tmpRegistry ?? new ActiveTmpRegistry();
        _stagingFileCopier = stagingFileCopier ?? new StagingFileCopier(logger, null, _fs, _ioGuard, _tmpRegistry);
        _scheduler = new LatestPathWorkScheduler(logger, initialSettings.MaxParallelTransfers, ProcessWorkItemAsync);
        _resolvedTargets = new ResolvedTargetPathCache(logger, resolvedTargetPathStateStore, initialSettings.RuntimeId, ownsStore: true);
    }

    public ConcurrentDictionary<string, FileTransferFingerprint> Fingerprints { get; } = new(PathKeyComparer.Comparer);

    internal LatestPathWorkScheduler Scheduler => _scheduler;
    internal IoGuard IoGuard => _ioGuard;
    internal ActiveTmpRegistry TmpRegistry => _tmpRegistry;
    internal IRemoteFs RemoteFs => _fs;

    internal Func<PathWorkItem, string, Task> BeforeTrashMoveAsync { get; set; } = static (_, _) => Task.CompletedTask;
    internal Func<PathWorkItem, string, Task> AfterTrashMoveAsync { get; set; } = static (_, _) => Task.CompletedTask;
    internal Func<PathWorkItem, string, Task> BeforeDeleteStateForgetAsync { get; set; } = static (_, _) => Task.CompletedTask;
    internal Func<PathWorkItem, string, Task> BeforeCommitAsync { get; set; } = static (_, _) => Task.CompletedTask;
    internal Func<PathWorkItem, string, Task> BeforeSourceDeleteAsync { get; set; } = static (_, _) => Task.CompletedTask;
    internal Func<PathWorkItem, Task> AfterDeleteProcessingAsync { get; set; } = static _ => Task.CompletedTask;
    internal Func<string, SourcePresence>? SourcePresenceProbe { get; set; }
    internal Func<PathWorkItem, string, bool, Task> AfterExistingTargetComparisonAsync { get; set; } =
        static (_, _, _) => Task.CompletedTask;
    internal Func<string, SourceFileStamp>? ReadyFileInfoProvider { get; set; }

    public void UpdateSyncOptions(SyncOptions settings)
    {
        _resolvedTargets.UpdateRuntimeId(settings.RuntimeId);

        if (!FileProcessingRules.IsEventEnabled(FileChangeKind.Deleted, settings))
        {
            Fingerprints.Clear();
        }
    }

    public void RestoreResolvedTargetRoots() => _resolvedTargets.Restore();

    public void ClearResolvedTargetRoots() => _resolvedTargets.Clear();

    public bool TrySkipInitialScan(string sourcePath, string context)
    {
        var settings = _getSyncOptions();
        if (!_initialScanSkipStateStore.IsSkipped(settings.RuntimeId, sourcePath))
        {
            return false;
        }

        _logger.LogDebug("Skipped {Context} because it was recorded in the initial-scan skip state: {Path}", context, sourcePath);
        return true;
    }

    public bool TryResolveTargetPath(string sourcePath, string targetRoot, out string targetPath)
    {
        targetPath = string.Empty;

        var mapper = _getPathMapper();
        if (mapper is null)
        {
            return false;
        }

        return TryGetOrCreateResolvedTargetPath(sourcePath, targetRoot, mapper, out targetPath);
    }

    internal async Task<string?> ResolveTargetPathAsync(string sourcePath, string targetRoot, CancellationToken ct)
    {
        var mapper = _getPathMapper();
        return mapper is null ? null : await ResolveCopyTargetAsync(sourcePath, targetRoot, mapper, _getSyncOptions(), ct).ConfigureAwait(false);
    }

    public void QueueCopy(string sourcePath, string label, CancellationToken stopToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || stopToken.IsCancellationRequested)
        {
            return;
        }

        _stopToken = stopToken;
        if (!TryNormalizeSourcePath(sourcePath, out var normalized))
        {
            return;
        }

        _scheduler.SignalPresent(normalized, label, stopToken);
        _logger.LogDebug(LogText.Get("CopyQueued"), label, sourcePath);
    }

    public void ScheduleMirrorDelete(string sourcePath, CancellationToken stopToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || stopToken.IsCancellationRequested)
        {
            return;
        }

        _stopToken = stopToken;
        if (!TryNormalizeSourcePath(sourcePath, out var normalized))
        {
            return;
        }

        _scheduler.SignalAbsent(normalized, LogText.Get("DeleteSyncContext"), stopToken);
    }

    public void RequestCopy(string sourcePath, string label, CancellationToken stopToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || stopToken.IsCancellationRequested)
        {
            return;
        }

        _stopToken = stopToken;
        if (TryNormalizeSourcePath(sourcePath, out var normalized))
        {
            _scheduler.RequestCopy(normalized, label, stopToken);
        }
    }

    public async Task CleanupTrackedTmpFilesAsync(TimeSpan totalBudget)
    {
        var tracked = _tmpRegistry.GetAllTracked();
        if (tracked.Count == 0)
        {
            return;
        }

        var deadline = DateTime.UtcNow.Add(totalBudget);
        foreach (var (tmpPath, targetRoot) in tracked)
        {
            var remainingMs = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remainingMs <= 0)
            {
                break;
            }

            try
            {
                await _ioGuard.RunAsync(
                    targetRoot,
                    () => _fs.Delete(tmpPath),
                    Math.Min(remainingMs, 1000),
                    CancellationToken.None,
                    trackHealth: false).ConfigureAwait(false);
                _tmpRegistry.Unregister(tmpPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "Best-effort stop cleanup skipped staging file: {StagingPath}", tmpPath);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _scheduler.Dispose();
        try
        {
            CleanupTrackedTmpFilesAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort staging cleanup during dispose failed.");
        }

        _resolvedTargets.Dispose();
        _readyStates.Clear();
        _copyAttempts.Clear();
        _deleteAttempts.Clear();
        Fingerprints.Clear();
    }

    private Task ProcessWorkItemAsync(PathWorkItem item, CancellationToken ct) =>
        item.DesiredState == DesiredSourceState.Present
            ? ProcessCopyAsync(item, ct)
            : ProcessDeleteAsync(item, ct);

    private async Task ProcessCopyAsync(PathWorkItem item, CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        try
        {
            var settings = _getSyncOptions();
            if (_initialScanSkipStateStore.IsSkipped(settings.RuntimeId, sourcePath))
            {
                ClearCopyTransientState(sourcePath);
                return;
            }

            var mapper = _getPathMapper();
            if (mapper is null)
            {
                _logger.LogWarning(LogText.Get("MappingNotInitializedCopy"), sourcePath);
                return;
            }

            if (TrySkipExcluded(mapper, sourcePath, LogText.Get("CopyContext")))
            {
                ClearCopyTransientState(sourcePath);
                return;
            }

            var readiness = await CheckReadyOnceAsync(item, settings, ct).ConfigureAwait(false);
            if (readiness.Status != ReadyStatus.Ready)
            {
                return;
            }

            if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present))
            {
                return;
            }

            var sourceStamp = readiness.Stamp;
            if (await ShouldSkipCopyAsync(sourcePath, sourceStamp, settings, mapper, ct).ConfigureAwait(false))
            {
                ClearCopyTransientState(sourcePath);
                return;
            }

            await TransferOnceAsync(item, sourceStamp, settings, mapper, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            FileOperationErrorHandler.Log(_logger, ex, LogText.Get("CopyOperation"), sourcePath);
        }
    }

    private async Task ProcessDeleteAsync(PathWorkItem item, CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        try
        {
            ClearCopyTransientState(sourcePath);

            if (!await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                _deleteAttempts.TryRemove(sourcePath, out _);
                return;
            }

            var settings = _getSyncOptions();
            if (_initialScanSkipStateStore.IsSkipped(settings.RuntimeId, sourcePath))
            {
                _deleteAttempts.TryRemove(sourcePath, out _);
                return;
            }

            var mapper = _getPathMapper();
            if (mapper is null)
            {
                _logger.LogWarning(LogText.Get("MappingNotInitializedDelete"), sourcePath);
                return;
            }

            if (TrySkipExcluded(mapper, sourcePath, LogText.Get("DeleteSyncContext")))
            {
                _deleteAttempts.TryRemove(sourcePath, out _);
                return;
            }

            var needsRetry = false;
            foreach (var targetRoot in settings.TargetRoots)
            {
                if (!await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
                {
                    _deleteAttempts.TryRemove(sourcePath, out _);
                    return;
                }

                var candidate = GetResolvedTargetPathForDelete(sourcePath, targetRoot, mapper);
                if (string.IsNullOrEmpty(candidate))
                {
                    continue;
                }

                FsStamp? destStamp;
                try
                {
                    destStamp = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(candidate), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EndpointUnavailableException or IoTimeoutException or IOException or UnauthorizedAccessException)
                {
                    needsRetry = true;
                    continue;
                }

                if (destStamp is null)
                {
                    continue;
                }

                if (!settings.BackupDeletedTargetsToTrash)
                {
                    await BeforeDeleteStateForgetAsync(item, candidate).ConfigureAwait(false);
                    if (await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
                    {
                        ForgetDeletedTargetState(sourcePath, candidate, settings);
                    }

                    continue;
                }

                try
                {
                    var moved = await MoveToTrashOnceAsync(item, targetRoot, candidate, settings, mapper, ct).ConfigureAwait(false);
                    if (!moved)
                    {
                        needsRetry = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    FileOperationErrorHandler.Log(_logger, ex, LogText.Get("MoveToTrashOperation"), candidate);
                    needsRetry = true;
                }
            }

            if (needsRetry && !ct.IsCancellationRequested)
            {
                var attempts = _deleteAttempts.AddOrUpdate(sourcePath, 1, static (_, c) => c + 1);
                if (attempts < settings.MaxAttemptsPerPath)
                {
                    var delayMs = ComputeBackoffDelayMs(settings, attempts);
                    _scheduler.RequestAfter(item, TimeSpan.FromMilliseconds(delayMs), _stopToken);
                }
                else
                {
                    _deleteAttempts.TryRemove(sourcePath, out _);
                    _logger.LogWarning(LogText.Get("TrashMoveTimeout"), sourcePath);
                }
            }
            else
            {
                _deleteAttempts.TryRemove(sourcePath, out _);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            FileOperationErrorHandler.Log(_logger, ex, LogText.Get("MoveToTrashOperation"), sourcePath);
        }
        finally
        {
            await AfterDeleteProcessingAsync(item).ConfigureAwait(false);
        }
    }

    private bool TrySkipExcluded(PathMapper mapper, string sourcePath, string context)
    {
        if (!mapper.IsExcluded(sourcePath))
        {
            return false;
        }

        _logger.LogDebug(LogText.Get("SkippedByIgnoreContext"), context, sourcePath);
        ForgetSourceState(sourcePath);
        return true;
    }

    internal enum SourcePresence { Present, Missing, Unknown }

    private async Task<SourcePresence> ProbeSourcePresenceAsync(string path, SyncOptions settings, CancellationToken ct)
    {
        if (SourcePresenceProbe is not null)
        {
            return await _ioGuard.RunAsync(settings.SourceRoot, () => SourcePresenceProbe(path), settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);
        }

        try
        {
            var stamp = await _ioGuard.RunAsync(settings.SourceRoot, () => _fs.Stat(path), settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);
            return stamp is not null ? SourcePresence.Present : SourcePresence.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SourcePresence.Unknown;
        }
    }

    private async Task<bool> CanContinueAbsentWorkAsync(PathWorkItem item, string sourcePath, CancellationToken ct)
    {
        if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Absent))
        {
            return false;
        }

        var presence = await ProbeSourcePresenceAsync(sourcePath, _getSyncOptions(), ct).ConfigureAwait(false);
        if (presence == SourcePresence.Missing)
        {
            return true;
        }

        if (presence == SourcePresence.Present)
        {
            QueueCopy(sourcePath, "Recreated", CancellationToken.None);
        }
        else
        {
            _logger.LogDebug("Could not determine whether the source is absent: {SourcePath}", sourcePath);
        }

        return false;
    }

    private void ForgetSourceState(string sourcePath)
    {
        Fingerprints.TryRemove(sourcePath, out _);
        _resolvedTargets.RemoveSource(sourcePath, _getSyncOptions().TargetRoots);
    }

    private void ClearCopyTransientState(string sourcePath)
    {
        _readyStates.TryRemove(sourcePath, out _);
        _copyAttempts.TryRemove(sourcePath, out _);
    }

    private bool TryNormalizeSourcePath(string path, out string normalized)
    {
        normalized = string.Empty;
        try
        {
            normalized = Path.GetFullPath(path);
            var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_getSyncOptions().SourceRoot));
            if (PathKeyComparer.Equals(normalized, sourceRoot) || !PathKeyComparer.StartsWith(normalized, sourceRoot + Path.DirectorySeparatorChar))
            {
                _logger.LogDebug("Ignored source path outside the configured root: {Path}", path);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger.LogWarning(ex, "Could not normalize source path: {Path}", path);
            return false;
        }
    }

    private enum ReadyStatus { Ready, Pending, Missing, TimedOut }

    private readonly record struct ReadyCheckResult(ReadyStatus Status, SourceFileStamp Stamp);

    private sealed class ReadyProgress
    {
        public long Generation;
        public DateTime FirstSeenUtc;
        public SourceFileStamp? LastStamp;
        public int StableCount;
    }

    private sealed class CopyAttemptState
    {
        public long Generation;
        public SourceFileStamp Stamp;
        public int Attempts;
        public HashSet<string> CompletedTargets { get; } = new(PathKeyComparer.Comparer);
    }

    private async Task<ReadyCheckResult> CheckReadyOnceAsync(PathWorkItem item, SyncOptions settings, CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        var readySignal = settings.ReadySignal ?? new ReadySignalOptions();
        readySignal.ApplyDefaults();

        if (readySignal.Mode == ReadySignalMode.RenameOnly)
        {
            var stamp = await StatSourceAsync(sourcePath, settings, ct).ConfigureAwait(false);
            if (stamp is null)
            {
                _readyStates.TryRemove(sourcePath, out _);
                return new ReadyCheckResult(ReadyStatus.Missing, default);
            }

            _readyStates.TryRemove(sourcePath, out _);
            return new ReadyCheckResult(ReadyStatus.Ready, new SourceFileStamp(stamp.Value.Length, stamp.Value.LastWriteUtc));
        }

        var now = DateTime.UtcNow;
        var progress = _readyStates.AddOrUpdate(
            sourcePath,
            _ => new ReadyProgress { Generation = item.Generation, FirstSeenUtc = now },
            (_, existing) =>
            {
                if (existing.Generation != item.Generation)
                {
                    existing.Generation = item.Generation;
                    existing.FirstSeenUtc = now;
                    existing.LastStamp = null;
                    existing.StableCount = 0;
                }

                return existing;
            });

        if (readySignal.Mode == ReadySignalMode.DoneFile)
        {
            var sourceExists = await StatSourceAsync(sourcePath, settings, ct).ConfigureAwait(false);
            if (sourceExists is null)
            {
                _readyStates.TryRemove(sourcePath, out _);
                _logger.LogDebug(LogText.Get("ReadySourceMissing"), settings.RuleId, sourcePath);
                return new ReadyCheckResult(ReadyStatus.Missing, default);
            }

            var doneStamp = await StatSourceAsync(sourcePath + readySignal.DoneFileSuffix, settings, ct).ConfigureAwait(false);
            if (doneStamp is null)
            {
                return ScheduleNextReadyCheckOrTimeout(item, settings, progress, now);
            }
        }

        SourceFileStamp current;
        try
        {
            if (ReadyFileInfoProvider is not null)
            {
                current = await _ioGuard.RunAsync(
                    settings.SourceRoot,
                    () => ReadyFileInfoProvider(sourcePath),
                    settings.IoTimeoutMs,
                    ct,
                    trackHealth: false).ConfigureAwait(false);
            }
            else
            {
                var stat = await StatSourceAsync(sourcePath, settings, ct).ConfigureAwait(false);
                if (stat is null)
                {
                    _readyStates.TryRemove(sourcePath, out _);
                    _logger.LogDebug(LogText.Get("ReadySourceMissing"), settings.RuleId, sourcePath);
                    return new ReadyCheckResult(ReadyStatus.Missing, default);
                }

                current = new SourceFileStamp(stat.Value.Length, stat.Value.LastWriteUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, LogText.Get("ReadySourceInfoFailed"), settings.RuleId, sourcePath);
            return ScheduleNextReadyCheckOrTimeout(item, settings, progress, now);
        }

        if (progress.LastStamp is SourceFileStamp prev && prev == current)
        {
            progress.StableCount++;
        }
        else
        {
            progress.LastStamp = current;
            progress.StableCount = 1;
        }

        if (progress.StableCount >= readySignal.StableChecks)
        {
            _readyStates.TryRemove(sourcePath, out _);
            return new ReadyCheckResult(ReadyStatus.Ready, current);
        }

        return ScheduleNextReadyCheckOrTimeout(item, settings, progress, now);
    }

    private ReadyCheckResult ScheduleNextReadyCheckOrTimeout(
        PathWorkItem item,
        SyncOptions settings,
        ReadyProgress progress,
        DateTime now)
    {
        var readySignal = settings.ReadySignal ?? new ReadySignalOptions();
        readySignal.ApplyDefaults();

        if ((now - progress.FirstSeenUtc).TotalMilliseconds >= readySignal.TimeoutMs)
        {
            _readyStates.TryRemove(item.SourcePath, out _);
            _logger.LogWarning(LogText.Get("ReadyTimeout"), settings.RuleId, item.SourcePath);
            return new ReadyCheckResult(ReadyStatus.TimedOut, default);
        }

        _scheduler.RequestAfter(
            item,
            TimeSpan.FromMilliseconds(readySignal.IntervalMs),
            _stopToken);
        return new ReadyCheckResult(ReadyStatus.Pending, default);
    }

    private async Task<FsStamp?> StatSourceAsync(string path, SyncOptions settings, CancellationToken ct) =>
        await _ioGuard.RunAsync(settings.SourceRoot, () => _fs.Stat(path), settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);

    private async Task<bool> ShouldSkipCopyAsync(
        string sourcePath,
        SourceFileStamp sourceStamp,
        SyncOptions settings,
        PathMapper mapper,
        CancellationToken ct)
    {
        if (!settings.OverwriteExisting &&
            await IsTargetSetSatisfiedAsync(sourcePath, sourceStamp, settings, mapper, requireCurrentMetadata: true, ct).ConfigureAwait(false))
        {
            _logger.LogDebug(LogText.Get("DestinationCurrentSkipped"), settings.RuleId, sourcePath);
            return true;
        }

        return false;
    }

    private async Task<bool> IsTargetSetSatisfiedAsync(
        string sourcePath,
        SourceFileStamp sourceStamp,
        SyncOptions settings,
        PathMapper mapper,
        bool requireCurrentMetadata,
        CancellationToken ct)
    {
        var anyExists = false;
        var hasAttemptableTarget = false;
        var missingAttemptableTarget = false;
        var now = DateTimeOffset.UtcNow;

        foreach (var targetRoot in settings.TargetRoots)
        {
            var canAttempt = _ioGuard.IsEndpointAvailable(targetRoot, now);
            hasAttemptableTarget |= canAttempt;
            if (!canAttempt)
            {
                continue;
            }

            FsStamp? destStamp;
            try
            {
                var candidate = await ResolveCopyTargetAsync(sourcePath, targetRoot, mapper, settings, ct).ConfigureAwait(false);
                if (candidate is null)
                {
                    return true;
                }

                destStamp = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(candidate), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is EndpointUnavailableException or IoTimeoutException or IOException or UnauthorizedAccessException)
            {
                missingAttemptableTarget = true;
                continue;
            }

            if (destStamp is null)
            {
                missingAttemptableTarget = true;
                continue;
            }

            if (!requireCurrentMetadata)
            {
                anyExists = true;
                continue;
            }

            var current = destStamp.Value.Length == sourceStamp.Length && destStamp.Value.LastWriteUtc >= sourceStamp.LastWriteUtc;
            if (current)
            {
                anyExists = true;
            }
            else
            {
                missingAttemptableTarget = true;
            }
        }

        return settings.TargetMode == TargetMode.FirstAvailable
            ? anyExists
            : hasAttemptableTarget && !missingAttemptableTarget;
    }

    private async Task TransferOnceAsync(
        PathWorkItem item,
        SourceFileStamp sourceStamp,
        SyncOptions settings,
        PathMapper mapper,
        CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        var attemptState = _copyAttempts.AddOrUpdate(
            sourcePath,
            _ => new CopyAttemptState { Generation = item.Generation, Stamp = sourceStamp },
            (_, existing) =>
            {
                if (existing.Generation != item.Generation || existing.Stamp != sourceStamp)
                {
                    existing.Generation = item.Generation;
                    existing.Stamp = sourceStamp;
                    existing.Attempts = 0;
                    existing.CompletedTargets.Clear();
                }

                return existing;
            });

        if (!await SourceStillMatchesAsync(sourcePath, sourceStamp, settings, ct).ConfigureAwait(false))
        {
            _copyAttempts.TryRemove(sourcePath, out _);
            _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
            return;
        }

        // If all required targets were already copied in an earlier attempt (e.g., retrying source delete),
        // proceed directly to source deletion without re-copying.
        if (ShouldFinishAfterTarget(settings, attemptState.CompletedTargets))
        {
            await HandlePostTransferSourceDeleteAsync(item, settings, sourceStamp, attemptState, ct).ConfigureAwait(false);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var remainingTargets = settings.TargetRoots
            .Where(root => !attemptState.CompletedTargets.Contains(root))
            .ToArray();

        var availableTargets = remainingTargets
            .Where(root => _ioGuard.IsEndpointAvailable(root, now))
            .ToArray();

        if (availableTargets.Length == 0)
        {
            _logger.LogWarning(LogText.Get("AllTargetsUnhealthy"), settings.RuleId);
            ScheduleCopyRetryOrPark(item, settings, attemptState, remainingTargets);
            return;
        }

        var hadUnfinishedTarget = remainingTargets.Length > availableTargets.Length;

        foreach (var targetRoot in availableTargets)
        {
            ct.ThrowIfCancellationRequested();

            string? destPath;
            try
            {
                destPath = await ResolveCopyTargetAsync(sourcePath, targetRoot, mapper, settings, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read source metadata for {SourcePath}.", sourcePath);
                ScheduleCopyRetryOrPark(item, settings, attemptState, remainingTargets);
                return;
            }

            if (destPath is null)
            {
                _logger.LogDebug(LogText.Get("TransferIgnoredByMapping"), settings.RuleId, sourcePath);
                _copyAttempts.TryRemove(sourcePath, out _);
                return;
            }

            if (InFlightMutations.ContainsKey(destPath))
            {
                hadUnfinishedTarget = true;
                continue;
            }

            if (!settings.OverwriteExisting)
            {
                FsStamp? existingDest;
                try
                {
                    existingDest = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(destPath), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EndpointUnavailableException or IoTimeoutException or IOException or UnauthorizedAccessException)
                {
                    hadUnfinishedTarget = true;
                    continue;
                }

                if (existingDest is not null)
                {
                    var matches = existingDest.Value.Length == sourceStamp.Length &&
                                  existingDest.Value.LastWriteUtc >= sourceStamp.LastWriteUtc;
                    await AfterExistingTargetComparisonAsync(item, targetRoot, matches).ConfigureAwait(false);
                    _logger.LogInformation(LogText.Get("KeepExisting"), settings.RuleId, destPath);
                    if (matches)
                    {
                        attemptState.CompletedTargets.Add(targetRoot);
                    }

                    if (ShouldFinishAfterTarget(settings, attemptState.CompletedTargets))
                    {
                        await HandlePostTransferSourceDeleteAsync(item, settings, sourceStamp, attemptState, ct).ConfigureAwait(false);
                        return;
                    }

                    continue;
                }
            }

            string? stagingPath = null;
            try
            {
                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(destDir))
                {
                    await _ioGuard.RunAsync(targetRoot, () => _fs.CreateDirectory(destDir), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
                }

                var candidateStagingPath = PathHelper.BuildStagingPath(destPath);
                var staged = await _stagingFileCopier.CopyAsync(sourcePath, sourceStamp, candidateStagingPath, settings, ct).ConfigureAwait(false);
                stagingPath = candidateStagingPath;

                if (!await SourceStillMatchesAsync(sourcePath, staged.SourceStamp, settings, ct).ConfigureAwait(false))
                {
                    _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
                    _copyAttempts.TryRemove(sourcePath, out _);
                    return;
                }

                await BeforeCommitAsync(item, stagingPath).ConfigureAwait(false);
                if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present))
                {
                    _copyAttempts.TryRemove(sourcePath, out _);
                    return;
                }

                await _ioGuard.RunAsync(targetRoot, () => MutatePath(destPath, ct, () =>
                {
                    if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present))
                    {
                        throw new OperationCanceledException(ct);
                    }

                    try
                    {
                        _fs.Move(candidateStagingPath, destPath, settings.OverwriteExisting);
                        _tmpRegistry.Unregister(candidateStagingPath);
                    }
                    catch (IOException) when (!settings.OverwriteExisting && _fs.Stat(destPath) is not null)
                    {
                        throw new DestinationAlreadyExistsException();
                    }
                }), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
                stagingPath = null;

                var fingerprint = new FileTransferFingerprint(staged.SourceStamp.Length, staged.SourceStamp.LastWriteUtc);
                _targetHealthRegistry.RecordSuccess(targetRoot, LogText.Get("CopySucceededHealthReason"));
                _copiedCounter.Add(1);

                if (FileProcessingRules.IsEventEnabled(FileChangeKind.Deleted, settings))
                {
                    Fingerprints[sourcePath] = fingerprint;
                }

                attemptState.CompletedTargets.Add(targetRoot);
                _logger.LogInformation(LogText.Get("CopySucceeded"), settings.RuleId, sourcePath, destPath);

                if (ShouldFinishAfterTarget(settings, attemptState.CompletedTargets))
                {
                    await HandlePostTransferSourceDeleteAsync(item, settings, staged.SourceStamp, attemptState, ct).ConfigureAwait(false);
                    return;
                }
            }
            catch (FileNotFoundException)
            {
                _logger.LogWarning(LogText.Get("SourceNotFound"), settings.RuleId, sourcePath);
                _copyAttempts.TryRemove(sourcePath, out _);
                return;
            }
            catch (SourceChangedException)
            {
                _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
                _copyAttempts.TryRemove(sourcePath, out _);
                return;
            }
            catch (DestinationAlreadyExistsException)
            {
                _logger.LogInformation(LogText.Get("KeepExisting"), settings.RuleId, destPath);
            }
            catch (EndpointUnavailableException)
            {
                hadUnfinishedTarget = true;
            }
            catch (IoTimeoutException)
            {
                hadUnfinishedTarget = true;
            }
            catch (DirectoryNotFoundException)
            {
                _logger.LogWarning(LogText.Get("TargetDirectoryMissing"), settings.RuleId, targetRoot);
                _targetHealthRegistry.RecordFailure(
                    targetRoot,
                    DateTimeOffset.UtcNow,
                    settings.InitialRetryDelayMs,
                    settings.MaxRetryDelayMs,
                    LogText.Get("DirectoryNotFoundReason"));
                hadUnfinishedTarget = true;
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, LogText.Get("TargetWriteIoTransient"), settings.RuleId, destPath);
                _targetHealthRegistry.RecordFailure(
                    targetRoot,
                    DateTimeOffset.UtcNow,
                    settings.InitialRetryDelayMs,
                    settings.MaxRetryDelayMs,
                    LogText.Get("WriteIoErrorReason"));
                hadUnfinishedTarget = true;
            }
            catch (UnauthorizedAccessException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, LogText.Get("TargetWriteAccessDenied"), settings.RuleId, destPath);
                _targetHealthRegistry.RecordFailure(
                    targetRoot,
                    DateTimeOffset.UtcNow,
                    settings.InitialRetryDelayMs,
                    settings.MaxRetryDelayMs,
                    LogText.Get("WriteAccessDeniedReason"));
                hadUnfinishedTarget = true;
            }
            finally
            {
                if (stagingPath is not null)
                {
                    await TryDeleteStagingFileAsync(stagingPath, targetRoot, settings).ConfigureAwait(false);
                }
            }
        }

        if (hadUnfinishedTarget && !ShouldFinishAfterTarget(settings, attemptState.CompletedTargets))
        {
            var pendingTargets = settings.TargetRoots
                .Where(root => !attemptState.CompletedTargets.Contains(root))
                .ToArray();
            ScheduleCopyRetryOrPark(item, settings, attemptState, pendingTargets);
        }
        else
        {
            _copyAttempts.TryRemove(sourcePath, out _);
        }
    }

    private async Task HandlePostTransferSourceDeleteAsync(
        PathWorkItem item,
        SyncOptions settings,
        SourceFileStamp copiedStamp,
        CopyAttemptState attemptState,
        CancellationToken ct)
    {
        if (!settings.DeleteSourceAfterCopy)
        {
            _copyAttempts.TryRemove(item.SourcePath, out _);
            return;
        }

        var enoughTargets = ShouldFinishAfterTarget(settings, attemptState.CompletedTargets);
        if (!enoughTargets)
        {
            return;
        }

        var deletedOrDone = await TryDeleteSourceOnceAsync(item, settings, copiedStamp, ct).ConfigureAwait(false);
        if (deletedOrDone)
        {
            _copyAttempts.TryRemove(item.SourcePath, out _);
        }
        else
        {
            ScheduleCopyRetryOrPark(item, settings, attemptState, Array.Empty<string>());
        }
    }

    private async Task<bool> TryDeleteSourceOnceAsync(
        PathWorkItem item,
        SyncOptions settings,
        SourceFileStamp copiedStamp,
        CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        try
        {
            if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present) ||
                !await SourceStillMatchesAsync(sourcePath, copiedStamp, settings, ct).ConfigureAwait(false))
            {
                _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
                return true;
            }

            await BeforeSourceDeleteAsync(item, sourcePath).ConfigureAwait(false);
            if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present) ||
                !await SourceStillMatchesAsync(sourcePath, copiedStamp, settings, ct).ConfigureAwait(false))
            {
                _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
                return true;
            }

            var deleted = await _ioGuard.RunAsync(settings.SourceRoot, () =>
            {
                var removed = false;
                MutatePath(sourcePath, ct, () =>
                {
                    var current = _fs.Stat(sourcePath);
                    if (current is not null && current.Value.Length == copiedStamp.Length &&
                        current.Value.LastWriteUtc == copiedStamp.LastWriteUtc &&
                        _scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Present))
                    {
                        _fs.Delete(sourcePath);
                        removed = true;
                    }
                });
                return removed;
            }, settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);
            if (!deleted)
            {
                _scheduler.MarkSourceChangedDetected(sourcePath, item.Generation, null, "SourceChanged");
                return true;
            }
            _resolvedTargets.RemoveSource(sourcePath, _getSyncOptions().TargetRoots);
            _logger.LogInformation(LogText.Get("SourceDeleted"), sourcePath);
            return true;
        }
        catch (FileNotFoundException)
        {
            _resolvedTargets.RemoveSource(sourcePath, _getSyncOptions().TargetRoots);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            _resolvedTargets.RemoveSource(sourcePath, _getSyncOptions().TargetRoots);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, LogText.Get("SourceDeleteIoTransient"), sourcePath);
            return false;
        }
        catch (UnauthorizedAccessException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, LogText.Get("SourceDeleteAccessDenied"), sourcePath);
            return false;
        }
    }

    private void ScheduleCopyRetryOrPark(
        PathWorkItem item,
        SyncOptions settings,
        CopyAttemptState attemptState,
        IReadOnlyList<string> pendingTargets)
    {
        attemptState.Attempts++;
        if (attemptState.Attempts >= settings.MaxAttemptsPerPath)
        {
            _copyAttempts.TryRemove(item.SourcePath, out _);
            _logger.LogWarning(
                "Rule {RuleId}: parked {SourcePath} after {Attempts} failed attempts; reconciliation will retry when targets recover.",
                settings.RuleId,
                item.SourcePath,
                attemptState.Attempts);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        long delayMs = ComputeBackoffDelayMs(settings, attemptState.Attempts);

        if (pendingTargets.Count > 0 && pendingTargets.All(t => !_ioGuard.IsEndpointAvailable(t, now)))
        {
            var nextAttempt = _targetHealthRegistry.GetNextAttemptUtc(pendingTargets, now);
            if (nextAttempt is not null)
            {
                var untilNext = (long)Math.Ceiling((nextAttempt.Value - now).TotalMilliseconds);
                delayMs = Math.Clamp(untilNext, Math.Max(20, settings.InitialRetryDelayMs), Math.Max(settings.InitialRetryDelayMs, settings.MaxRetryDelayMs));
            }
        }

        _scheduler.RequestAfter(item, TimeSpan.FromMilliseconds(delayMs), _stopToken);
    }

    private static long ComputeBackoffDelayMs(SyncOptions settings, int attempts)
    {
        var initial = Math.Max(20, settings.InitialRetryDelayMs);
        var max = Math.Max(initial, settings.MaxRetryDelayMs);
        var shift = Math.Min(Math.Max(0, attempts - 1), 16);
        return Math.Min(max, initial * (1L << shift));
    }

    private async Task<bool> SourceStillMatchesAsync(string path, SourceFileStamp stamp, SyncOptions settings, CancellationToken ct)
    {
        var current = await StatSourceAsync(path, settings, ct).ConfigureAwait(false);
        return current is not null && current.Value.Length == stamp.Length && current.Value.LastWriteUtc == stamp.LastWriteUtc;
    }

    // Retain ownership until the filesystem call actually returns, including after IoGuard times out.
    private static void MutatePath(string path, CancellationToken ct, Action mutation)
    {
        if (!InFlightMutations.TryAdd(path, 0))
        {
            throw new EndpointUnavailableException(path, $"A previous mutation of '{path}' is still in progress.");
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            mutation();
        }
        finally
        {
            InFlightMutations.TryRemove(path, out _);
        }
    }

    private static bool ShouldFinishAfterTarget(SyncOptions settings, HashSet<string> completedTargets) =>
        settings.TargetMode == TargetMode.FirstAvailable
            ? completedTargets.Count > 0
            : settings.TargetRoots.All(completedTargets.Contains);

    private async Task<bool> MoveToTrashOnceAsync(
        PathWorkItem item,
        string targetRoot,
        string destPath,
        SyncOptions settings,
        PathMapper mapper,
        CancellationToken ct)
    {
        var sourcePath = item.SourcePath;
        try
        {
            if (!await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                return true;
            }

            var destStamp = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(destPath), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
            if (destStamp is null)
            {
                _logger.LogDebug(LogText.Get("DestinationAlreadyDeleted"), destPath);
                if (await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
                {
                    ForgetDeletedTargetState(sourcePath, destPath, settings);
                }

                return true;
            }

            var trashPath = mapper.GetTrashPath(destPath);
            var trashDir = Path.GetDirectoryName(trashPath);
            if (!string.IsNullOrEmpty(trashDir))
            {
                await _ioGuard.RunAsync(targetRoot, () =>
                {
                    _fs.CreateDirectory(trashDir);
                    EnsureTrashAttributes(trashDir);
                }, settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
            }

            var finalTrashPath = await _ioGuard.RunAsync(targetRoot, () => PathHelper.GetUniqueFilePath(trashPath),
                settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);

            await BeforeTrashMoveAsync(item, destPath).ConfigureAwait(false);
            if (!await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                return true;
            }

            await _ioGuard.RunAsync(targetRoot, () => MutatePath(destPath, ct, () =>
            {
                if (!_scheduler.IsCurrent(sourcePath, item.Generation, DesiredSourceState.Absent))
                {
                    throw new OperationCanceledException(ct);
                }

                _fs.Move(destPath, finalTrashPath, overwrite: false);
            }), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);

            await AfterTrashMoveAsync(item, finalTrashPath).ConfigureAwait(false);
            if (!await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                await RestoreTrashIfSafeAsync(targetRoot, finalTrashPath, destPath, settings).ConfigureAwait(false);
                return true;
            }

            _deletedCounter.Add(1);
            ForgetDeletedTargetState(sourcePath, destPath, settings);
            _logger.LogInformation(LogText.Get("MovedToTrash"), destPath, finalTrashPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            if (await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                ForgetDeletedTargetState(sourcePath, destPath, settings);
            }

            return true;
        }
        catch (DirectoryNotFoundException)
        {
            if (await CanContinueAbsentWorkAsync(item, sourcePath, ct).ConfigureAwait(false))
            {
                ForgetDeletedTargetState(sourcePath, destPath, settings);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is EndpointUnavailableException or IoTimeoutException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, LogText.Get("TrashMoveIoTransient"), destPath);
            return false;
        }
    }

    private async Task RestoreTrashIfSafeAsync(string targetRoot, string trashPath, string destinationPath, SyncOptions settings)
    {
        try
        {
            var trashExists = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(trashPath), settings.IoTimeoutMs, CancellationToken.None, trackHealth: false).ConfigureAwait(false);
            var destExists = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(destinationPath), settings.IoTimeoutMs, CancellationToken.None, trackHealth: false).ConfigureAwait(false);
            if (trashExists is null || destExists is not null)
            {
                return;
            }

            await _ioGuard.RunAsync(targetRoot, () => _fs.Move(trashPath, destinationPath, overwrite: false), settings.IoTimeoutMs, CancellationToken.None, trackHealth: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not restore target after a superseded delete: {TrashPath}", trashPath);
        }
    }

    private void RemoveResolvedTargetPath(string sourcePath, string? targetRoot) => _resolvedTargets.Remove(sourcePath, targetRoot);

    private void ForgetDeletedTargetState(string sourcePath, string destPath, SyncOptions settings)
    {
        Fingerprints.TryRemove(sourcePath, out _);
        RemoveResolvedTargetPath(sourcePath, PathHelper.GetContainingRoot(destPath, settings.TargetRoots));
    }

    private void EnsureTrashAttributes(string trashDir)
    {
#if WINDOWS
        try
        {
            var info = new DirectoryInfo(trashDir);
            if ((info.Attributes & FileAttributes.Hidden) == 0)
            {
                info.Attributes |= FileAttributes.Hidden;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not mark trash directory as hidden: {TrashDirectory}", trashDir);
        }
#else
        _ = trashDir;
#endif
    }

    private bool TryGetOrCreateResolvedTargetPath(string sourcePath, string targetRoot, PathMapper mapper, out string targetPath)
    {
        var success = _resolvedTargets.TryResolve(sourcePath, targetRoot, mapper, out targetPath);
        if (!success)
        {
            Fingerprints.TryRemove(sourcePath, out _);
        }

        return success;
    }

    private async Task<string?> ResolveCopyTargetAsync(
        string sourcePath, string targetRoot, PathMapper mapper, SyncOptions settings, CancellationToken ct)
    {
        var creationUtc = mapper.HasDynamicTemplates
            ? await _ioGuard.RunAsync(settings.SourceRoot, () => ResolvedTargetPathCache.GetSourceCreationUtc(sourcePath),
                settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false)
            : null;
        ct.ThrowIfCancellationRequested();
        if (_resolvedTargets.TryResolve(sourcePath, targetRoot, mapper, creationUtc, out var targetPath))
        {
            return targetPath;
        }

        Fingerprints.TryRemove(sourcePath, out _);
        return null;
    }

    private string GetResolvedTargetPathForDelete(string sourcePath, string targetRoot, PathMapper mapper)
    {
        var targetPath = _resolvedTargets.ResolveForDelete(sourcePath, targetRoot, mapper);
        if (string.IsNullOrEmpty(targetPath))
        {
            Fingerprints.TryRemove(sourcePath, out _);
        }

        return targetPath;
    }

    private async Task TryDeleteStagingFileAsync(string path, string targetRoot, SyncOptions settings)
    {
        try
        {
            await _ioGuard.RunAsync(
                targetRoot,
                () => _fs.Delete(path),
                Math.Min(settings.IoTimeoutMs, 5000),
                CancellationToken.None,
                trackHealth: false).ConfigureAwait(false);
            _tmpRegistry.Unregister(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _tmpRegistry.MarkPendingDelete(path, targetRoot);
            _logger.LogWarning(ex, "Could not delete staging file: {StagingPath}", path);
        }
    }
}
