internal sealed class SyncRuleRuntime : IDisposable
{
    private readonly ILogger _logger;
    private readonly PathTemplateRenderer _templateRenderer;
    private readonly Counter<long> _copiedCounter;
    private readonly Counter<long> _deletedCounter;
    private readonly Counter<long> _reconcileCounter;
    private readonly IRemoteFs _fs;
    private readonly IoGuard _ioGuard;
    private readonly ActiveTmpRegistry _tmpRegistry;
    private readonly FileTransferCoordinator _transfers;
    private readonly FileWatcherManager _watchers;
    private readonly ReconciliationManager _reconciliation;
    private readonly InitialScanSkipStateStore _initialScanSkipStateStore;

    private RuntimeState _runtime = RuntimeState.Empty;
    private CancellationToken _stopToken;
    private bool _initialized;
    private bool _disposed;
    private CancellationTokenSource? _seedCancellation;
    private Task? _seedTask;

    public SyncRuleRuntime(
        ILogger logger,
        PathTemplateRenderer templateRenderer,
        Counter<long> copiedCounter,
        Counter<long> deletedCounter,
        Counter<long> reconcileCounter,
        ResolvedTargetPathStateStore resolvedTargetPathStateStore,
        InitialScanSkipStateStore initialScanSkipStateStore,
        SyncOptions initialOptions,
        IRemoteFs? remoteFs = null)
    {
        _logger = logger;
        _templateRenderer = templateRenderer;
        _copiedCounter = copiedCounter;
        _deletedCounter = deletedCounter;
        _reconcileCounter = reconcileCounter;
        _initialScanSkipStateStore = initialScanSkipStateStore;
        _runtime = RuntimeState.Create(initialOptions, logger, templateRenderer);
        HealthRegistry = new TargetHealthRegistry(logger);
        _fs = remoteFs ?? PhysicalFs.Instance;
        _ioGuard = new IoGuard(HealthRegistry, () => Current.Options, logger);
        _tmpRegistry = new ActiveTmpRegistry();

        _transfers = new FileTransferCoordinator(
            logger,
            HealthRegistry,
            () => Current.Options,
            () => Current.PathMapper,
            _copiedCounter,
            _deletedCounter,
            resolvedTargetPathStateStore,
            initialScanSkipStateStore,
            stagingFileCopier: null,
            remoteFs: _fs,
            ioGuard: _ioGuard,
            tmpRegistry: _tmpRegistry);

        _watchers = new FileWatcherManager(logger, () => Current.Options, OnChange, OnDelete, reason => _reconciliation?.RequestRun(reason));

        _reconciliation = new ReconciliationManager(
            logger,
            () => Current.Options,
            _transfers.TryResolveTargetPath,
            _transfers.RequestCopy,
            HealthRegistry,
            _initialScanSkipStateStore,
            () => _reconcileCounter.Add(1),
            remoteFs: _fs,
            ioGuard: _ioGuard,
            tmpRegistry: _tmpRegistry,
            resolveTargetPathAsync: _transfers.ResolveTargetPathAsync);
    }

    public TargetHealthRegistry HealthRegistry { get; }

    public FileTransferCoordinator Transfers => _transfers;

    internal ReconciliationManager Reconciliation => _reconciliation;

    internal FileWatcherManager Watchers => _watchers;

    public SyncOptions Options => Current.Options;

    internal Task InitialScan => _seedTask ?? Task.CompletedTask;

    public bool RequiresRecreate(SyncOptions prepared)
    {
        var current = Current.Options;
        return current.MaxParallelTransfers != prepared.MaxParallelTransfers;
    }

    private RuntimeState Current => Volatile.Read(ref _runtime);

    public void Update(SyncOptions prepared, CancellationToken stopToken, DateTime startupUtc)
    {
        if (_disposed)
        {
            return;
        }

        _stopToken = stopToken;
        var previous = Current;
        var next = RuntimeState.Create(prepared, _logger, _templateRenderer);
        var isFirstUpdate = !_initialized;
        var resetResolvedTargets = _initialized && previous.PathResolutionChanged(next);

        if (resetResolvedTargets)
        {
            _seedCancellation?.Cancel();
        }

        Volatile.Write(ref _runtime, next);
        HealthRegistry.SyncTargets(prepared.TargetRoots);
        _transfers.UpdateSyncOptions(prepared);

        if (resetResolvedTargets)
        {
            _transfers.ClearResolvedTargetRoots();
        }
        else if (isFirstUpdate && next.PathMapper.HasDynamicTemplates)
        {
            _transfers.RestoreResolvedTargetRoots();
        }

        var pollingOnly = _watchers.Update(prepared);
        if (isFirstUpdate && prepared.SkipInitialScan)
        {
            _seedCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            _seedTask = SeedInitialScanAsync(prepared, startupUtc, _seedCancellation.Token);
        }

        _reconciliation.Configure(prepared, _stopToken, pollingOnly, _seedTask);
        _initialized = true;

        _logger.LogInformation(
            LogText.Get("RuleApplied"),
            prepared.RuleId,
            prepared.SourceRoot,
            prepared.TargetMode);
    }

    private async Task SeedInitialScanAsync(SyncOptions settings, DateTime startupUtc, CancellationToken ct)
    {
        using var seedToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = seedToken.Token;
        try
        {
            await _ioGuard.RunAsync(settings.SourceRoot,
                () => _initialScanSkipStateStore.SeedFromSourceRoot(settings, _fs, token, startupUtc),
                settings.ReconcileHardTimeoutMs, token, trackHealth: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            seedToken.Cancel();
            _logger.LogWarning(ex, "Rule {RuleId}: background initial-scan skip seeding did not complete.", settings.RuleId);
        }
    }

    private void OnChange(FileChangeKind watcherEvent, string path, string? oldPath)
    {
        if (watcherEvent == FileChangeKind.Renamed)
        {
            HandleRename(path, oldPath);
            return;
        }

        var runtime = Current;
        var settings = runtime.Options;

        if (!FileProcessingRules.IsEventEnabled(watcherEvent, settings))
        {
            _logger.LogDebug(LogText.Get("EventDisabled"), settings.RuleId, watcherEvent, path);
            return;
        }

        if (!FileProcessingRules.ShouldProcessNameOnly(path, runtime.FileExtensions, _logger))
        {
            return;
        }

        if (runtime.PathMapper.IsExcluded(path))
        {
            _logger.LogDebug(LogText.Get("EventIgnoredByMapping"), settings.RuleId, path);
            return;
        }

        _transfers.QueueCopy(path, FileProcessingRules.EventLabel(watcherEvent), _stopToken);
    }

    private void HandleRename(string newPath, string? oldPath)
    {
        QueueRenamedNewPath(newPath);

        if (!string.IsNullOrWhiteSpace(oldPath))
        {
            ScheduleRenamedOldPath(oldPath);
        }
    }

    private void QueueRenamedNewPath(string path)
    {
        var runtime = Current;
        var settings = runtime.Options;

        if (!FileProcessingRules.IsEventEnabled(FileChangeKind.Renamed, settings))
        {
            _logger.LogDebug(LogText.Get("EventDisabled"), settings.RuleId, FileChangeKind.Renamed, path);
            return;
        }

        if (!FileProcessingRules.ShouldProcessNameOnly(path, runtime.FileExtensions, _logger))
        {
            return;
        }

        if (runtime.PathMapper.IsExcluded(path))
        {
            _logger.LogDebug(LogText.Get("EventIgnoredByMapping"), settings.RuleId, path);
            return;
        }

        _transfers.QueueCopy(path, FileProcessingRules.EventLabel(FileChangeKind.Renamed), _stopToken);
    }

    private void ScheduleRenamedOldPath(string path)
    {
        var runtime = Current;
        var settings = runtime.Options;

        if (!FileProcessingRules.IsEventEnabled(FileChangeKind.Deleted, settings))
        {
            _logger.LogDebug(LogText.Get("DeleteEventDisabled"), settings.RuleId, path);
            return;
        }

        if (!FileProcessingRules.ShouldProcessNameOnly(path, runtime.FileExtensions, _logger))
        {
            return;
        }

        if (runtime.PathMapper.IsExcluded(path))
        {
            _logger.LogDebug(LogText.Get("DeleteEventIgnoredByMapping"), settings.RuleId, path);
            return;
        }

        _transfers.ScheduleMirrorDelete(path, _stopToken);
    }

    private void OnDelete(string path)
    {
        var runtime = Current;
        var settings = runtime.Options;

        if (!FileProcessingRules.IsEventEnabled(FileChangeKind.Deleted, settings))
        {
            _logger.LogDebug(LogText.Get("DeleteEventDisabled"), settings.RuleId, path);
            return;
        }

        if (!FileProcessingRules.ShouldProcessNameOnly(path, runtime.FileExtensions, _logger))
        {
            return;
        }

        if (runtime.PathMapper.IsExcluded(path))
        {
            _logger.LogDebug(LogText.Get("DeleteEventIgnoredByMapping"), settings.RuleId, path);
            return;
        }

        _transfers.ScheduleMirrorDelete(path, _stopToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _seedCancellation?.Cancel();
        _seedCancellation?.Dispose();
        _watchers.Dispose();
        _reconciliation.Dispose();
        _transfers.Dispose();
        _initialScanSkipStateStore.Dispose();
    }
}
