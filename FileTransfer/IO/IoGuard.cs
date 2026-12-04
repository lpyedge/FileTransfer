internal sealed class EndpointUnavailableException : IOException
{
    public EndpointUnavailableException(string endpoint, string message) : base(message)
    {
        Endpoint = endpoint;
    }

    public string Endpoint { get; }
}

internal sealed class IoTimeoutException : IOException
{
    public IoTimeoutException(string endpoint, string message) : base(message)
    {
        Endpoint = endpoint;
    }

    public string Endpoint { get; }
}

internal sealed class IoGuard
{
    private readonly TargetHealthRegistry _healthRegistry;
    private readonly Func<SyncOptions> _getSyncOptions;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _inFlight = new(PathKeyComparer.Comparer);
    private readonly Dictionary<string, int> _abandoned = new(PathKeyComparer.Comparer);

    public IoGuard(TargetHealthRegistry healthRegistry, Func<SyncOptions> getSyncOptions, ILogger logger)
    {
        _healthRegistry = healthRegistry;
        _getSyncOptions = getSyncOptions;
        _logger = logger;
    }

    public int GetAbandonedCount(string endpoint)
    {
        lock (_sync)
        {
            return _abandoned.GetValueOrDefault(endpoint);
        }
    }

    public bool IsEndpointAvailable(string endpoint, DateTimeOffset now) =>
        GetAbandonedCount(endpoint) < _getSyncOptions().MaxAbandonedPerEndpoint &&
        _healthRegistry.CanAttempt(endpoint, now);

    public Task RunAsync(
        string endpoint,
        Action op,
        int? timeoutMsOverride = null,
        CancellationToken ct = default,
        bool trackHealth = true) =>
        RunAsync(endpoint, () => { op(); return true; }, timeoutMsOverride, ct, trackHealth);

    public Task<T> RunAsync<T>(
        string endpoint,
        Func<T> op,
        int? timeoutMsOverride = null,
        CancellationToken ct = default,
        bool trackHealth = true) =>
        RunCoreAsync(endpoint, token => Task.Run(op, token), timeoutMsOverride, ct, trackHealth, null, null);

    public Task<T> RunStreamAsync<T>(
        string endpoint,
        Func<Task<T>> op,
        int timeoutMs,
        CancellationToken ct,
        bool trackHealth,
        Action onAbandoned,
        Action<Task<T>> onFinished) =>
        RunCoreAsync(endpoint, token => Task.Run(op, token), timeoutMs, ct, trackHealth, onAbandoned, onFinished);

    private async Task<T> RunCoreAsync<T>(
        string endpoint,
        Func<CancellationToken, Task<T>> start,
        int? timeoutMsOverride,
        CancellationToken ct,
        bool trackHealth,
        Action? onAbandoned,
        Action<Task<T>>? onFinished)
    {
        ct.ThrowIfCancellationRequested();
        var settings = _getSyncOptions();
        var timeoutMs = Math.Max(100, timeoutMsOverride ?? settings.IoTimeoutMs);
        var limit = Math.Max(1, settings.MaxAbandonedPerEndpoint);
        var isProbe = false;
        lock (_sync)
        {
            var active = _inFlight.GetValueOrDefault(endpoint);
            if (active >= limit ||
                (trackHealth && !_healthRegistry.TryAcquireProbe(endpoint, DateTimeOffset.UtcNow, out isProbe)))
            {
                throw new EndpointUnavailableException(endpoint, $"Endpoint '{endpoint}' is unavailable or at its I/O limit.");
            }

            _inFlight[endpoint] = active + 1;
        }

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opTask = start(startCts.Token);
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeoutMs, delayCts.Token);
        if (await Task.WhenAny(opTask, delayTask).ConfigureAwait(false) == opTask)
        {
            delayCts.Cancel();
            try
            {
                var result = await opTask.ConfigureAwait(false);
                if (isProbe)
                {
                    _healthRegistry.RecordSuccess(endpoint, "ProbeSucceeded");
                }

                return result;
            }
            catch (Exception ex)
            {
                if (isProbe && ex is IOException or UnauthorizedAccessException)
                {
                    RecordFailure(ex.GetType().Name);
                }
                else if (isProbe)
                {
                    _healthRegistry.ReleaseProbe(endpoint);
                }

                throw;
            }
            finally
            {
                lock (_sync)
                {
                    Decrement(_inFlight, endpoint);
                }
            }
        }

        startCts.Cancel();
        var canceled = ct.IsCancellationRequested;
        if (trackHealth && !canceled)
        {
            RecordFailure("IoTimeout");
        }

        onAbandoned?.Invoke();
        lock (_sync)
        {
            _abandoned[endpoint] = _abandoned.GetValueOrDefault(endpoint) + 1;
        }

        _ = opTask.ContinueWith(completed =>
        {
            try
            {
                _ = completed.Exception;
                onFinished?.Invoke(completed);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cleanup after abandoned I/O failed on endpoint {Endpoint}.", endpoint);
            }
            finally
            {
                if (isProbe && canceled)
                {
                    _healthRegistry.ReleaseProbe(endpoint);
                }

                lock (_sync)
                {
                    Decrement(_abandoned, endpoint);
                    Decrement(_inFlight, endpoint);
                }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        ct.ThrowIfCancellationRequested();
        _logger.LogWarning("I/O operation on endpoint {Endpoint} timed out after {TimeoutMs}ms and was abandoned.", endpoint, timeoutMs);
        throw new IoTimeoutException(endpoint, $"I/O operation on '{endpoint}' timed out after {timeoutMs}ms.");

        void RecordFailure(string reason) =>
            _healthRegistry.RecordFailure(endpoint, DateTimeOffset.UtcNow, settings.InitialRetryDelayMs, settings.MaxRetryDelayMs, reason);
    }

    private static void Decrement(Dictionary<string, int> counts, string endpoint)
    {
        if (counts[endpoint] == 1)
        {
            counts.Remove(endpoint);
        }
        else
        {
            counts[endpoint]--;
        }
    }
}
