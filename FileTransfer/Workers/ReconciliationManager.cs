internal delegate bool TryResolveTargetPathDelegate(string sourcePath, string targetRoot, out string targetPath);

internal sealed class ReconciliationManager : IDisposable
{
    /// <summary>Delay before a catch-up run after watcher events were lost (lets the burst settle).</summary>
    internal static readonly TimeSpan LostEventsRunDelay = TimeSpan.FromSeconds(2);

    /// <summary>Delay between batches while a catch-up pass is still pending.</summary>
    internal static readonly TimeSpan CatchUpContinuationDelay = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly Func<SyncOptions> _getSyncOptions;
    private readonly TryResolveTargetPathDelegate _tryResolveTargetPath;
    private readonly Func<string, string, CancellationToken, Task<string?>>? _resolveTargetPathAsync;
    private readonly Action<string, string, CancellationToken> _requestCopy;
    private readonly InitialScanSkipStateStore _initialScanSkipStateStore;
    private readonly Action _onRunCompleted;
    private readonly IRemoteFs _fs;
    private readonly IoGuard _ioGuard;
    private readonly ActiveTmpRegistry _tmpRegistry;

    private System.Threading.Timer? _timer;
    private System.Threading.Timer? _followUpTimer;
    private CancellationToken _stopToken;
    private readonly object _runSync = new();
    private CancellationTokenSource? _currentPass;
    private Timer? _watchdog;
    private int _followUpScheduled;
    private int _disposed;
    private bool _skipNextRun;
    private Task? _initialScan;

    // The watchdog uses monotonic timestamps. Pass epochs prevent superseded scans from queuing work.
    private long _passEpoch;
    private long _heartbeat;
    private long _runStarted;

    // A scan that reaches its file or duration limit resumes from this cursor on the next pass.
    private string? _resumeAfterPath;
    private string? _cursorSourceRoot;

    // Every lost-event notification bumps _lostEventsGeneration. A full pass that started at or
    // after a given generation covers it; until then catch-up batches run back to back.
    private long _lostEventsGeneration;
    private long _coveredGeneration;
    private long _passStartGeneration;
    private DateTime _passStartedAt;
    private long _passScanned;
    private int _passBatches;

    public ReconciliationManager(
        ILogger logger,
        Func<SyncOptions> getSyncOptions,
        TryResolveTargetPathDelegate tryResolveTargetPath,
        Action<string, string, CancellationToken> requestCopy,
        TargetHealthRegistry healthRegistry,
        InitialScanSkipStateStore initialScanSkipStateStore,
        Action onRunCompleted,
        IRemoteFs? remoteFs = null,
        IoGuard? ioGuard = null,
        ActiveTmpRegistry? tmpRegistry = null,
        Func<string, string, CancellationToken, Task<string?>>? resolveTargetPathAsync = null)
    {
        _logger = logger;
        _getSyncOptions = getSyncOptions;
        _tryResolveTargetPath = tryResolveTargetPath;
        _resolveTargetPathAsync = resolveTargetPathAsync;
        _requestCopy = requestCopy;
        _initialScanSkipStateStore = initialScanSkipStateStore;
        _onRunCompleted = onRunCompleted;
        _fs = remoteFs ?? PhysicalFs.Instance;
        _ioGuard = ioGuard ?? new IoGuard(healthRegistry, getSyncOptions, logger);
        _tmpRegistry = tmpRegistry ?? new ActiveTmpRegistry();
    }

    public ReconciliationManager(
        ILogger logger,
        Func<SyncOptions> getSyncOptions,
        TryResolveTargetPathDelegate tryResolveTargetPath,
        Action<string, string, CancellationToken> queueCopy,
        TargetHealthRegistry healthRegistry,
        Action onRunCompleted)
        : this(logger, getSyncOptions, tryResolveTargetPath, queueCopy, healthRegistry, new InitialScanSkipStateStore(logger), onRunCompleted)
    {
    }

    public void Configure(SyncOptions settings, CancellationToken stopToken, bool pollingOnlyNetworkSource = false, Task? initialScan = null)
    {
        _stopToken = stopToken;
        _initialScan = initialScan;
        var isFirstConfigure = _timer is null;
        _timer?.Dispose();

        if (isFirstConfigure)
        {
            _skipNextRun = settings.SkipInitialScan && initialScan is null;
        }

        if (!PathKeyComparer.Comparer.Equals(_cursorSourceRoot ?? string.Empty, settings.SourceRoot ?? string.Empty))
        {
            _cursorSourceRoot = settings.SourceRoot;
            _resumeAfterPath = null;
        }

        _followUpTimer ??= new System.Threading.Timer(_ =>
        {
            Interlocked.Exchange(ref _followUpScheduled, 0);
            Trigger();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        var effectiveIntervalMs = pollingOnlyNetworkSource && !settings.ReconciliationIntervalExplicit
            ? Math.Min(settings.ReconciliationIntervalMs, SyncOptions.NetworkPollingReconciliationIntervalMs)
            : settings.ReconciliationIntervalMs;
        var interval = TimeSpan.FromMilliseconds(Math.Max(1000, effectiveIntervalMs));
        _timer = new System.Threading.Timer(_ => Trigger(), null, isFirstConfigure && initialScan is null ? TimeSpan.Zero : interval, interval);
        if (isFirstConfigure && initialScan is not null)
        {
            _ = initialScan.ContinueWith(_ => Trigger(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Requests a complete reconciliation pass as soon as possible, e.g. because the file
    /// watcher dropped notifications. Cheap and safe to call from watcher threads.
    /// </summary>
    public void RequestRun(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stopToken.IsCancellationRequested)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _lostEventsGeneration);
        if (ScheduleFollowUp(LostEventsRunDelay))
        {
            _logger.LogWarning(LogText.Get("ReconciliationRequested"), _getSyncOptions().RuleId, reason, generation);
        }
    }

    internal void TriggerNow() => Trigger();

    internal Task RunOnceForTestAsync(CancellationToken ct = default)
    {
        return RunAsync(Interlocked.Increment(ref _passEpoch), ct);
    }

    private bool CatchUpPending => Interlocked.Read(ref _lostEventsGeneration) > Interlocked.Read(ref _coveredGeneration);

    private bool ScheduleFollowUp(TimeSpan delay)
    {
        var timer = _followUpTimer;
        if (timer is null || Volatile.Read(ref _disposed) != 0 || Interlocked.CompareExchange(ref _followUpScheduled, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            timer.Change(delay, Timeout.InfiniteTimeSpan);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void TouchHeartbeat(long epoch)
    {
        lock (_runSync)
        {
            if (IsCurrentEpoch(epoch))
            {
                _heartbeat = Environment.TickCount64;
            }
        }
    }

    private bool IsCurrentEpoch(long epoch) => Volatile.Read(ref _passEpoch) == epoch;

    private void Trigger()
    {
        lock (_runSync)
        {
            if (_stopToken.IsCancellationRequested || _disposed != 0 || _currentPass is not null || _initialScan is { IsCompleted: false })
            {
                return;
            }

            var epoch = Interlocked.Increment(ref _passEpoch);
            var pass = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            _currentPass = pass;
            _runStarted = _heartbeat = Environment.TickCount64;
            _watchdog ??= new Timer(_ => CheckWatchdog());
            var settings = _getSyncOptions();
            var checkInterval = Math.Clamp(Math.Min(settings.IoTimeoutMs, settings.ReconcileHardTimeoutMs) / 4, 25, 1000);
            _watchdog.Change(checkInterval, checkInterval);

            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(epoch, pass.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (pass.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, LogText.Get("ReconciliationFailed"));
                }
                finally
                {
                    lock (_runSync)
                    {
                        if (IsCurrentEpoch(epoch))
                        {
                            _currentPass = null;
                            _watchdog?.Change(Timeout.Infinite, Timeout.Infinite);
                            if (CatchUpPending && !_stopToken.IsCancellationRequested)
                            {
                                ScheduleFollowUp(CatchUpContinuationDelay);
                            }
                        }

                        pass.Dispose();
                    }
                }
            });
        }
    }

    private void CheckWatchdog()
    {
        lock (_runSync)
        {
            if (_currentPass is not { } stalled || _disposed != 0 || _stopToken.IsCancellationRequested)
            {
                return;
            }

            var settings = _getSyncOptions();
            var now = Environment.TickCount64;
            if (now - _heartbeat < settings.IoTimeoutMs && now - _runStarted < settings.ReconcileHardTimeoutMs)
            {
                return;
            }

            _logger.LogWarning("Rule {RuleId}: reconciliation watchdog reset a stalled pass.", settings.RuleId);
            Interlocked.Increment(ref _passEpoch);
            _currentPass = null;
            stalled.Cancel();
            Trigger();
        }
    }

    private async Task RunAsync(long epoch, CancellationToken ct)
    {
        TouchHeartbeat(epoch);

        if (_skipNextRun && !CatchUpPending)
        {
            _skipNextRun = false;
            _logger.LogInformation(LogText.Get("ReconciliationInitialSkipped"));
            if (IsCurrentEpoch(epoch))
            {
                _onRunCompleted();
            }

            return;
        }

        _skipNextRun = false;

        var settings = _getSyncOptions();
        if (ct.IsCancellationRequested || !IsCurrentEpoch(epoch))
        {
            return;
        }

        var sourceExists = false;
        if (settings.WatchEvents.Created || settings.WatchEvents.Changed)
        {
            try
            {
                sourceExists = await _ioGuard.RunAsync(
                    settings.SourceRoot,
                    () => _fs.DirectoryExists(settings.SourceRoot),
                    settings.IoTimeoutMs,
                    ct,
                    trackHealth: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, LogText.Get("ReconciliationEnumerationFailed"), settings.SourceRoot);
                sourceExists = false;
            }
        }

        TouchHeartbeat(epoch);
        if (!IsCurrentEpoch(epoch))
        {
            return;
        }

        var targetListings = new TargetDirectoryListingCache(_logger, _fs, _ioGuard, _tmpRegistry, settings, () => TouchHeartbeat(epoch));

        if ((settings.WatchEvents.Created || settings.WatchEvents.Changed) && sourceExists)
        {
            await ReconcileMissingCopiesAsync(settings, epoch, targetListings, ct).ConfigureAwait(false);
        }
        else
        {
            if (IsCurrentEpoch(epoch))
            {
                Interlocked.Exchange(ref _coveredGeneration, Interlocked.Read(ref _lostEventsGeneration));
            }
        }

        if (IsCurrentEpoch(epoch) && !ct.IsCancellationRequested)
        {
            await targetListings.SweepUnlistedTargetRootsAsync(settings.TargetRoots, ct).ConfigureAwait(false);
            await RetryPendingTmpDeletesAsync(settings, ct).ConfigureAwait(false);
            if (IsCurrentEpoch(epoch) && !ct.IsCancellationRequested)
            {
                _onRunCompleted();
            }
        }
    }

    private async Task ReconcileMissingCopiesAsync(
        SyncOptions settings,
        long epoch,
        TargetDirectoryListingCache targetListings,
        CancellationToken ct)
    {
        var extensions = FileProcessingRules.NormalizeFileExtensions(settings.FileExtensions);
        var scanned = 0;

        var hardDeadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1000, settings.ReconcileHardTimeoutMs));
        var maxFiles = Math.Max(1, settings.MaxReconciliationFilesPerRun);

        var resumeAfter = _resumeAfterPath;
        if (resumeAfter is null)
        {
            _passStartGeneration = Interlocked.Read(ref _lostEventsGeneration);
            _passStartedAt = DateTime.UtcNow;
            _passScanned = 0;
            _passBatches = 0;
        }

        _passBatches++;

        string? lastFile = null;
        var enumerationCompleted = false;
        var startedAt = DateTime.UtcNow;

        IReadOnlyList<(string Path, long Length, DateTime LastWriteUtc)>? sourceEntries;
        try
        {
            sourceEntries = await _ioGuard.RunAsync(
                settings.SourceRoot,
                () =>
                {
                    var list = new List<(string Path, long Length, DateTime LastWriteUtc)>();
                    var cursor = resumeAfter;
                    foreach (var entry in _fs.List(settings.SourceRoot, settings.IncludeSubdirectories))
                    {
                        TouchHeartbeat(epoch);
                        if (!IsCurrentEpoch(epoch) || ct.IsCancellationRequested)
                        {
                            return (IReadOnlyList<(string Path, long Length, DateTime LastWriteUtc)>)list;
                        }

                        if (cursor is not null)
                        {
                            if (PathKeyComparer.Comparer.Equals(entry.Path, cursor))
                            {
                                cursor = null;
                            }

                            continue;
                        }

                        list.Add(entry);
                        if (list.Count > maxFiles)
                        {
                            break;
                        }
                    }

                    enumerationCompleted = cursor is null;
                    return (IReadOnlyList<(string Path, long Length, DateTime LastWriteUtc)>)list;
                },
                Math.Max(settings.IoTimeoutMs, settings.ReconcileHardTimeoutMs),
                ct,
                trackHealth: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, LogText.Get("ReconciliationEnumerationFailed"), settings.SourceRoot);
            return;
        }

        if (!IsCurrentEpoch(epoch) || ct.IsCancellationRequested)
        {
            return;
        }

        var deadline = startedAt.AddMilliseconds(Math.Max(1000, settings.MaxReconciliationDurationMs));
        foreach (var entry in sourceEntries)
        {
            TouchHeartbeat(epoch);
            if (ct.IsCancellationRequested || !IsCurrentEpoch(epoch) || DateTime.UtcNow >= hardDeadline)
            {
                return;
            }

            var file = entry.Path;
            var hitFileLimit = scanned >= maxFiles;
            if (hitFileLimit || (scanned > 0 && DateTime.UtcNow >= deadline))
            {
                _resumeAfterPath = lastFile ?? _resumeAfterPath;
                _logger.LogDebug(
                    LogText.Get("ReconciliationResourceLimit"),
                    settings.RuleId,
                    scanned,
                    maxFiles,
                    hitFileLimit ? "MaxFiles" : "MaxDuration",
                    (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);
                return;
            }

            scanned++;
            _passScanned++;
            lastFile = file;

            if (_initialScanSkipStateStore.IsSkipped(settings.RuntimeId, file))
            {
                continue;
            }

            if (!FileProcessingRules.ShouldProcessNameOnly(file, extensions, _logger))
            {
                continue;
            }

            var stamp = new SourceFileStamp(entry.Length, entry.LastWriteUtc);
            if (await ShouldQueueMissingCopyAsync(settings, file, stamp, targetListings, ct).ConfigureAwait(false))
            {
                if (!IsCurrentEpoch(epoch))
                {
                    return;
                }

                _logger.LogInformation(LogText.Get("ReconciliationMismatchFound"), settings.RuleId, file);
                _requestCopy(file, "Reconcile", _stopToken);
            }
        }

        if (!enumerationCompleted || ct.IsCancellationRequested || !IsCurrentEpoch(epoch))
        {
            if (IsCurrentEpoch(epoch))
            {
                _resumeAfterPath = lastFile;
            }

            return;
        }

        _resumeAfterPath = null;
        if (_passBatches > 1)
        {
            _logger.LogInformation(
                LogText.Get("ReconciliationPassCompleted"),
                settings.RuleId,
                _passScanned,
                _passBatches,
                (long)(DateTime.UtcNow - _passStartedAt).TotalSeconds);
        }

        var covered = Interlocked.Read(ref _coveredGeneration);
        if (_passStartGeneration > covered)
        {
            _logger.LogInformation(LogText.Get("ReconciliationCatchUpCompleted"), settings.RuleId);
            Interlocked.Exchange(ref _coveredGeneration, _passStartGeneration);
        }
    }

    private async Task<bool> ShouldQueueMissingCopyAsync(
        SyncOptions settings,
        string file,
        SourceFileStamp source,
        TargetDirectoryListingCache targetListings,
        CancellationToken ct)
    {
        var hasResolvableTarget = false;
        var currentInAnyTarget = false;
        var missingOrStaleHealthyTarget = false;

        foreach (var targetRoot in settings.TargetRoots)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            if (!_ioGuard.IsEndpointAvailable(targetRoot, DateTimeOffset.UtcNow))
            {
                continue;
            }

            string? candidate;
            try
            {
                candidate = _resolveTargetPathAsync is null
                    ? _tryResolveTargetPath(file, targetRoot, out var path) ? path : null
                    : await _resolveTargetPathAsync(file, targetRoot, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not resolve target path for {SourcePath}.", file);
                return false;
            }
            if (candidate is null)
            {
                continue;
            }

            hasResolvableTarget = true;

            var current = await IsTargetCurrentAsync(source, targetRoot, candidate, settings, targetListings, ct).ConfigureAwait(false);
            currentInAnyTarget |= current;

            if (!current)
            {
                missingOrStaleHealthyTarget = true;
            }
        }

        if (!hasResolvableTarget)
        {
            _logger.LogDebug(LogText.Get("ReconciliationNoTargetPath"), settings.RuleId, file);
            return false;
        }

        return settings.TargetMode == TargetMode.FirstAvailable
            ? !currentInAnyTarget
            : missingOrStaleHealthyTarget;
    }

    private async Task<bool> IsTargetCurrentAsync(
        SourceFileStamp source,
        string targetRoot,
        string targetPath,
        SyncOptions settings,
        TargetDirectoryListingCache targetListings,
        CancellationToken ct)
    {
        try
        {
            var lookup = await targetListings.TryGetStampAsync(targetRoot, targetPath, ct).ConfigureAwait(false);
            bool exists;
            SourceFileStamp dest;
            if (lookup.FromListing)
            {
                exists = lookup.Exists;
                dest = lookup.Stamp;
            }
            else
            {
                var stat = await _ioGuard.RunAsync(targetRoot, () => _fs.Stat(targetPath), settings.IoTimeoutMs, ct, trackHealth: true).ConfigureAwait(false);
                exists = stat is not null;
                dest = stat is not null ? new SourceFileStamp(stat.Value.Length, stat.Value.LastWriteUtc) : default;
            }

            return exists && dest.Length == source.Length && dest.LastWriteUtc >= source.LastWriteUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, LogText.Get("ReconciliationTargetInfoFailed"), settings.RuleId, targetPath);
            return false;
        }
    }

    private async Task RetryPendingTmpDeletesAsync(SyncOptions settings, CancellationToken ct)
    {
        var pending = _tmpRegistry.GetPendingDeletes();
        if (pending.Count == 0)
        {
            return;
        }

        foreach (var (tmpPath, targetRoot) in pending)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await _ioGuard.RunAsync(targetRoot, () => _fs.Delete(tmpPath), settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);
                _tmpRegistry.Unregister(tmpPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Deferred staging file delete retry failed: {StagingPath}", tmpPath);
            }
        }
    }

    private readonly record struct ListingLookupResult(bool FromListing, bool Exists, SourceFileStamp Stamp);

    /// <summary>
    /// Caches target directory listings for one pass and checks each listing for expired staging files.
    /// </summary>
    private sealed class TargetDirectoryListingCache
    {
        internal const int MaxEntriesPerDirectory = 200_000;

        private readonly ILogger _logger;
        private readonly IRemoteFs _fs;
        private readonly IoGuard _ioGuard;
        private readonly ActiveTmpRegistry _tmpRegistry;
        private readonly SyncOptions _settings;
        private readonly Action _touchHeartbeat;
        private readonly Dictionary<string, Dictionary<string, SourceFileStamp>?> _directories = new(PathKeyComparer.Comparer);

        public TargetDirectoryListingCache(
            ILogger logger,
            IRemoteFs fs,
            IoGuard ioGuard,
            ActiveTmpRegistry tmpRegistry,
            SyncOptions settings,
            Action touchHeartbeat)
        {
            _logger = logger;
            _fs = fs;
            _ioGuard = ioGuard;
            _tmpRegistry = tmpRegistry;
            _settings = settings;
            _touchHeartbeat = touchHeartbeat;
        }

        public async Task<ListingLookupResult> TryGetStampAsync(string targetRoot, string targetPath, CancellationToken ct)
        {
            var directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
            {
                return new ListingLookupResult(false, false, default);
            }

            if (!_directories.TryGetValue(directory, out var listing))
            {
                listing = await LoadAsync(targetRoot, directory, ct).ConfigureAwait(false);
                _directories[directory] = listing;
            }

            if (listing is null)
            {
                return new ListingLookupResult(false, false, default);
            }

            var exists = listing.TryGetValue(Path.GetFileName(targetPath), out var stamp);
            return new ListingLookupResult(true, exists, stamp);
        }

        public async Task SweepUnlistedTargetRootsAsync(IReadOnlyList<string> targetRoots, CancellationToken ct)
        {
            foreach (var root in targetRoots)
            {
                if (ct.IsCancellationRequested || _directories.ContainsKey(root))
                {
                    continue;
                }

                if (!_ioGuard.IsEndpointAvailable(root, DateTimeOffset.UtcNow))
                {
                    continue;
                }

                var listing = await LoadAsync(root, root, ct).ConfigureAwait(false);
                _directories[root] = listing;
            }
        }

        private async Task<Dictionary<string, SourceFileStamp>?> LoadAsync(string targetRoot, string directory, CancellationToken ct)
        {
            List<string>? staleTmps = null;
            var cutoffUtc = DateTime.UtcNow.AddMilliseconds(-_settings.GetEffectiveTmpMaxAgeMs());

            Dictionary<string, SourceFileStamp>? listing;
            try
            {
                listing = await _ioGuard.RunAsync(
                    targetRoot,
                    () =>
                    {
                        var map = new Dictionary<string, SourceFileStamp>(PathKeyComparer.Comparer);
                        if (!_fs.DirectoryExists(directory))
                        {
                            return map;
                        }

                        foreach (var entry in _fs.List(directory, recurse: false))
                        {
                            _touchHeartbeat();
                            var fileName = Path.GetFileName(entry.Path);
                            if (ActiveTmpRegistry.IsOwnedStagingFileName(fileName))
                            {
                                if (!_tmpRegistry.IsActive(entry.Path) && entry.LastWriteUtc < cutoffUtc)
                                {
                                    staleTmps ??= new List<string>();
                                    staleTmps.Add(entry.Path);
                                }

                                continue;
                            }

                            if (map.Count >= MaxEntriesPerDirectory)
                            {
                                return null;
                            }

                            map[fileName] = new SourceFileStamp(entry.Length, entry.LastWriteUtc);
                        }

                        return map;
                    },
                    _settings.IoTimeoutMs,
                    ct,
                    trackHealth: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not list target directory {Directory}; falling back to per-file checks.", directory);
                return null;
            }

            _touchHeartbeat();

            if (staleTmps is not null)
            {
                foreach (var tmpPath in staleTmps)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await _ioGuard.RunAsync(targetRoot, () => _fs.Delete(tmpPath), _settings.IoTimeoutMs, ct, trackHealth: false).ConfigureAwait(false);
                        _tmpRegistry.Unregister(tmpPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Could not delete stale staging file during reconciliation: {StagingPath}", tmpPath);
                    }
                }
            }

            return listing;
        }
    }

    public void Dispose()
    {
        lock (_runSync)
        {
            _disposed = 1;
            Interlocked.Increment(ref _passEpoch);
            _currentPass?.Cancel();
            _watchdog?.Dispose();
            _watchdog = null;
        }
        _timer?.Dispose();
        _timer = null;
        _followUpTimer?.Dispose();
        _followUpTimer = null;
    }
}
