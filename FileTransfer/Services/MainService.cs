internal sealed class MainService : BackgroundService
{
    private static readonly Meter ServiceMeter = new("FileTransfer.MainService");

    private readonly ILogger<MainService> _logger;
    private readonly ISyncOptionsProvider _settingsProvider;
    private readonly AppPathsOptions _appPaths;
    private readonly IRemoteFs _fs;
    private readonly PathTemplateRenderer _templateRenderer = new();
    private readonly Dictionary<string, SyncRuleRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _applySync = new();

    private FileTransferCoordinator? _transfers;
    private CancellationToken _stopToken;
    private bool _subscribed;
    private DateTime _startedUtc;
    private readonly TaskCompletionSource<Task> _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Counter<long> _copiedCounter = ServiceMeter.CreateCounter<long>("files_copied");
    private readonly Counter<long> _deletedCounter = ServiceMeter.CreateCounter<long>("files_moved_to_trash");
    private readonly Counter<long> _reconcileCounter = ServiceMeter.CreateCounter<long>("reconcile_runs");

    public MainService(
        ILogger<MainService> logger,
        ISyncOptionsProvider settingsProvider,
        AppPathsOptions appPaths,
        IRemoteFs? remoteFs = null)
    {
        _logger = logger;
        _settingsProvider = settingsProvider;
        _appPaths = appPaths;
        _fs = remoteFs ?? PhysicalFs.Instance;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _startedUtc = DateTime.UtcNow;
        _settingsProvider.OptionsChanged += OnOptionsChanged;
        _subscribed = true;
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Bound the wait for watcher setup and the startup scan.
            await _startup.Task.Unwrap().WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopToken = stoppingToken;
        lock (_applySync)
        {
            if (ApplySyncOptions(_settingsProvider.Current, _startedUtc))
            {
                _logger.LogInformation(LogText.Get("ServiceStarted"));
            }
            else
            {
                _logger.LogError(LogText.Get("ServiceStartConfigFailed"));
            }

            _startup.TrySetResult(Task.WhenAll(_runtimes.Values.Select(runtime => runtime.InitialScan)));
        }

        return Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private void OnOptionsChanged(IReadOnlyList<SyncOptions> updated)
    {
        try
        {
            if (ApplySyncOptions(updated))
            {
                _logger.LogInformation(LogText.Get("ConfigReloadApplied"), updated.Count);
            }
            else
            {
                _logger.LogWarning(LogText.Get("ConfigReloadRejected"));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, LogText.Get("ConfigReloadFailed"));
        }
    }

    private bool ApplySyncOptions(IReadOnlyList<SyncOptions> candidates, DateTime? startupUtc = null)
    {
        lock (_applySync)
        {
            if (!SyncOptionsSetValidator.TryPrepareAll(candidates, _logger, _templateRenderer, out var preparedRules))
            {
                return false;
            }

            var desiredKeys = new HashSet<string>(preparedRules.Select(rule => rule.RuntimeKey), StringComparer.OrdinalIgnoreCase);
            foreach (var existingKey in _runtimes.Keys.ToArray())
            {
                if (desiredKeys.Contains(existingKey))
                {
                    continue;
                }

                _logger.LogInformation(LogText.Get("RuntimeStopped"), existingKey);
                _runtimes[existingKey].Dispose();
                _runtimes.Remove(existingKey);
            }

            foreach (var prepared in preparedRules)
            {
                if (_runtimes.TryGetValue(prepared.RuntimeKey, out var existingRuntime) && existingRuntime.RequiresRecreate(prepared))
                {
                    _logger.LogInformation(LogText.Get("RuntimeQueueChanged"), prepared.RuntimeKey);
                    existingRuntime.Dispose();
                    _runtimes.Remove(prepared.RuntimeKey);
                }

                if (!_runtimes.TryGetValue(prepared.RuntimeKey, out var runtime))
                {
                    var resolvedTargetPathStateStore = new ResolvedTargetPathStateStore(
                        _logger,
                        _appPaths.ResolvedTargetPathStatePath(prepared.RuleId));
                    var initialScanSkipStateStore = new InitialScanSkipStateStore(
                        _logger,
                        _appPaths.InitialScanSkipStatePath(prepared.RuleId));

                    runtime = new SyncRuleRuntime(
                        _logger,
                        _templateRenderer,
                        _copiedCounter,
                        _deletedCounter,
                        _reconcileCounter,
                        resolvedTargetPathStateStore,
                        initialScanSkipStateStore,
                        prepared,
                        _fs);
                    _runtimes.Add(prepared.RuntimeKey, runtime);
                    _logger.LogInformation(LogText.Get("RuntimeStarted"), prepared.RuntimeKey);
                }

                runtime.Update(prepared, _stopToken, startupUtc ?? DateTime.UtcNow);
            }

            var firstRuntime = _runtimes.Values.FirstOrDefault();
            _transfers = firstRuntime?.Transfers;
            return true;
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeComponents();
        _logger.LogInformation(LogText.Get("ServiceStopped"));
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        DisposeComponents();
        base.Dispose();
    }

    private void DisposeComponents()
    {
        if (_subscribed)
        {
            _settingsProvider.OptionsChanged -= OnOptionsChanged;
            _subscribed = false;
        }

        lock (_applySync)
        {
            foreach (var runtime in _runtimes.Values)
            {
                runtime.Dispose();
            }

            _runtimes.Clear();
            _transfers = null;
        }
    }
}
