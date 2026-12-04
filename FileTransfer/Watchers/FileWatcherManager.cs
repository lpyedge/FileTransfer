internal sealed class FileWatcherManager : IDisposable
{
    /// <summary>
    /// ReadDirectoryChangesW rejects buffers larger than 64 KB on network shares (SMB limit).
    /// </summary>
    internal const int MaxNetworkInternalBufferSize = 65536;
    internal const int MaxEventChannelCapacity = 16384;

    private static readonly HashSet<string> NetworkFileSystemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cifs",
        "smb3",
        "smbfs",
        "nfs",
        "nfs4"
    };

    private readonly record struct WatcherEvent(FileChangeKind Kind, string Path, string? OldPath);

    private readonly ILogger _logger;
    private readonly Func<SyncOptions> _getSyncOptions;
    private readonly Action<FileChangeKind, string, string?> _onChange;
    private readonly Action<string> _onDelete;
    private readonly Action<string> _onEventsLost;
    private readonly object _sync = new();

    private readonly Channel<WatcherEvent> _events;
    private int _eventsDropped;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _dispatcher;

    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _restartTimer;
    private int _restartAttempts;
    private bool _disposed;
    private bool _isPollingOnly;

    private FileSystemEventHandler? _onCreatedHandler;
    private FileSystemEventHandler? _onChangedHandler;
    private RenamedEventHandler? _onRenamedHandler;
    private FileSystemEventHandler? _onDeletedHandler;
    private ErrorEventHandler? _onErrorHandler;

    public FileWatcherManager(
        ILogger logger,
        Func<SyncOptions> getSyncOptions,
        Action<FileChangeKind, string, string?> onChange,
        Action<string> onDelete,
        Action<string>? onEventsLost = null)
    {
        _logger = logger;
        _getSyncOptions = getSyncOptions;
        _onChange = onChange;
        _onDelete = onDelete;
        _onEventsLost = onEventsLost ?? (static _ => { });
        _events = Channel.CreateBounded<WatcherEvent>(new BoundedChannelOptions(MaxEventChannelCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        }, _ => Interlocked.Exchange(ref _eventsDropped, 1));
        _dispatcher = Task.Run(DispatchAsync);
    }

    public bool IsPollingOnly => Volatile.Read(ref _isPollingOnly);

    public bool Update(SyncOptions settings)
    {
        var needsRestart = false;
        var pollingOnly = ShouldUsePollingOnly(settings);

        lock (_sync)
        {
            if (_disposed)
            {
                return pollingOnly;
            }

            CancelRestartTimer();
            DisposeWatcher();
            Volatile.Write(ref _isPollingOnly, pollingOnly);

            if (pollingOnly)
            {
                _logger.LogInformation(
                    "Rule {RuleId}: FileSystemWatcher disabled (watcher={WatcherMode}, networkSource={IsNetwork}); using reconciliation polling.",
                    settings.RuleId,
                    settings.Watcher,
                    IsNetworkPath(settings.SourceRoot));
                return true;
            }

            needsRestart = !TryStartWatcher(settings);
        }

        if (needsRestart)
        {
            ScheduleRestart();
        }

        return false;
    }

    internal static bool ShouldUsePollingOnly(SyncOptions settings, Func<string, string?>? readProcMounts = null) =>
        settings.Watcher switch
        {
            WatcherMode.Off => true,
            WatcherMode.On => false,
            _ => IsNetworkPath(settings.SourceRoot, readProcMounts)
        };

    internal static int GetEffectiveInternalBufferSize(string sourceRoot, int configured)
    {
        var size = configured > 0 ? configured : MaxNetworkInternalBufferSize;
        return IsNetworkPath(sourceRoot) ? Math.Min(size, MaxNetworkInternalBufferSize) : size;
    }

    internal static bool IsNetworkPath(string path, Func<string, string?>? readProcMounts = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (OperatingSystem.IsLinux() || readProcMounts is not null)
        {
            var mountsContent = readProcMounts is not null
                ? readProcMounts("/proc/mounts")
                : TryReadLinuxProcMounts();

            if (!string.IsNullOrEmpty(mountsContent) && IsLinuxNetworkMount(path, mountsContent))
            {
                return true;
            }
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? TryReadLinuxProcMounts()
    {
        try
        {
            return File.Exists("/proc/mounts") ? File.ReadAllText("/proc/mounts") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsLinuxNetworkMount(string path, string mountsContent)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
            if (normalized.Length == 0)
            {
                normalized = "/";
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string? bestFsType = null;
        var bestMountLength = -1;

        foreach (var rawLine in mountsContent.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            var mountPoint = parts[1].Replace(@"\040", " ", StringComparison.Ordinal).TrimEnd('/');
            if (mountPoint.Length == 0)
            {
                mountPoint = "/";
            }

            var fsType = parts[2];
            var matches = mountPoint == "/"
                ? normalized.StartsWith("/", StringComparison.Ordinal)
                : normalized.Equals(mountPoint, StringComparison.Ordinal) ||
                  normalized.StartsWith(mountPoint + "/", StringComparison.Ordinal);

            if (matches && mountPoint.Length > bestMountLength)
            {
                bestMountLength = mountPoint.Length;
                bestFsType = fsType;
            }
        }

        return bestFsType is not null && NetworkFileSystemTypes.Contains(bestFsType);
    }

    internal void InjectEventForTest(FileChangeKind kind, string path, string? oldPath = null) =>
        Post(kind, path, oldPath);

    private bool TryStartWatcher(SyncOptions settings)
    {
        if (!Directory.Exists(settings.SourceRoot))
        {
            _logger.LogWarning(LogText.Get("WatcherSourceMissing"), settings.SourceRoot);
            return false;
        }

        var watcher = new FileSystemWatcher(settings.SourceRoot)
        {
            IncludeSubdirectories = settings.IncludeSubdirectories,
            NotifyFilter = GetNotifyFilters(settings),
            InternalBufferSize = GetEffectiveInternalBufferSize(settings.SourceRoot, settings.WatcherInternalBufferSize)
        };

        ConfigureFilters(watcher, FileProcessingRules.NormalizeFileExtensions(settings.FileExtensions));

        _onErrorHandler = OnWatcherError;
        watcher.Error += _onErrorHandler;

        if (FileProcessingRules.IsEventEnabled(FileChangeKind.Created, settings))
        {
            _onCreatedHandler = (_, e) => Post(FileChangeKind.Created, e.FullPath, null);
            watcher.Created += _onCreatedHandler;
        }

        if (FileProcessingRules.IsEventEnabled(FileChangeKind.Changed, settings))
        {
            _onChangedHandler = (_, e) => Post(FileChangeKind.Changed, e.FullPath, null);
            watcher.Changed += _onChangedHandler;
        }

        if (FileProcessingRules.IsEventEnabled(FileChangeKind.Renamed, settings))
        {
            _onRenamedHandler = (_, e) => Post(FileChangeKind.Renamed, e.FullPath, e.OldFullPath);
            watcher.Renamed += _onRenamedHandler;
        }

        if (FileProcessingRules.IsEventEnabled(FileChangeKind.Deleted, settings))
        {
            _onDeletedHandler = (_, e) => Post(FileChangeKind.Deleted, e.FullPath, null);
            watcher.Deleted += _onDeletedHandler;
        }

        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
        _restartAttempts = 0;
        return true;
    }

    private void Post(FileChangeKind kind, string path, string? oldPath) =>
        _events.Writer.TryWrite(new WatcherEvent(kind, path, oldPath));

    private async Task DispatchAsync()
    {
        var pending = new Dictionary<string, (WatcherEvent Event, long DueTicks)>(PathKeyComparer.Comparer);
        var reader = _events.Reader;
        var ct = _disposeCts.Token;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (pending.Count == 0)
                {
                    if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                else
                {
                    var now = Environment.TickCount64;
                    var earliestDue = long.MaxValue;
                    foreach (var entry in pending.Values)
                    {
                        if (entry.DueTicks < earliestDue)
                        {
                            earliestDue = entry.DueTicks;
                        }
                    }

                    var waitMs = Math.Max(0L, earliestDue - now);
                    if (waitMs > 0 && !reader.TryPeek(out _))
                    {
                        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var waitTask = reader.WaitToReadAsync(delayCts.Token).AsTask();
                        var delayTask = Task.Delay((int)Math.Min(waitMs, 5000L), delayCts.Token);
                        var finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
                        delayCts.Cancel();
                        if (ReferenceEquals(finished, waitTask))
                        {
                            if (!await waitTask.ConfigureAwait(false))
                            {
                                break;
                            }
                        }
                    }
                }

                var settings = _getSyncOptions();
                var coalesceMs = Math.Max(0, settings.CoalesceMs);

                for (var i = 0; i < MaxEventChannelCapacity && reader.TryRead(out var evt); i++)
                {
                    if (coalesceMs == 0 || evt.Kind is FileChangeKind.Deleted or FileChangeKind.Renamed)
                    {
                        pending.Remove(evt.Path);
                        if (evt.OldPath is not null)
                        {
                            pending.Remove(evt.OldPath);
                        }
                        DispatchSingle(evt);
                    }
                    else
                    {
                        if (pending.TryGetValue(evt.Path, out var existing))
                        {
                            pending[evt.Path] = (evt, existing.DueTicks);
                        }
                        else if (pending.Count < MaxEventChannelCapacity)
                        {
                            pending.Add(evt.Path, (evt, Environment.TickCount64 + coalesceMs));
                        }
                        else
                        {
                            Interlocked.Exchange(ref _eventsDropped, 1);
                        }
                    }
                }

                if (Interlocked.Exchange(ref _eventsDropped, 0) != 0)
                {
                    NotifyEventsLost("WatcherQueueOverflow");
                }

                if (pending.Count > 0)
                {
                    var now = Environment.TickCount64;
                    List<string>? dueKeys = null;
                    foreach (var pair in pending)
                    {
                        if (pair.Value.DueTicks <= now)
                        {
                            dueKeys ??= new List<string>();
                            dueKeys.Add(pair.Key);
                        }
                    }

                    if (dueKeys is not null)
                    {
                        foreach (var key in dueKeys)
                        {
                            if (pending.Remove(key, out var item))
                            {
                                DispatchSingle(item.Event);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void DispatchSingle(WatcherEvent evt)
    {
        try
        {
            if (evt.Kind == FileChangeKind.Deleted)
            {
                _onDelete(evt.Path);
            }
            else
            {
                _onChange(evt.Kind, evt.Path, evt.OldPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, LogText.Get("WatcherEventDispatchFailed"), evt.Kind, evt.Path);
        }
    }

    private void ConfigureFilters(FileSystemWatcher watcher, IReadOnlyCollection<string> extensions)
    {
        watcher.Filter = "*.*";
        if (extensions.Count == 0)
        {
            return;
        }

        watcher.Filters.Clear();
        foreach (var ext in extensions)
        {
            watcher.Filters.Add($"*{ext}");
        }
    }

    private System.IO.NotifyFilters GetNotifyFilters(SyncOptions settings)
    {
        if (settings.NotifyFilters is not { Length: > 0 })
        {
            return System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.DirectoryName | System.IO.NotifyFilters.LastWrite;
        }

        var filters = (System.IO.NotifyFilters)0;
        foreach (var item in settings.NotifyFilters)
        {
            if (Enum.TryParse<System.IO.NotifyFilters>(item, true, out var parsed))
            {
                filters |= parsed;
            }
        }

        return filters == 0
            ? System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.DirectoryName | System.IO.NotifyFilters.LastWrite
            : filters;
    }

    private void OnWatcherError(object? sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        if (ex is InternalBufferOverflowException)
        {
            _logger.LogWarning(ex, LogText.Get("WatcherBufferOverflow"), _getSyncOptions().SourceRoot);
            NotifyEventsLost("WatcherBufferOverflow");
            return;
        }

        _logger.LogWarning(ex, LogText.Get("WatcherErrorRestart"));
        ScheduleRestart();
    }

    private void NotifyEventsLost(string reason)
    {
        try
        {
            _onEventsLost(reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, LogText.Get("WatcherEventDispatchFailed"), reason, _getSyncOptions().SourceRoot);
        }
    }

    private void ScheduleRestart(TimeSpan? delay = null)
    {
        lock (_sync)
        {
            if (_disposed || _restartTimer is not null || Volatile.Read(ref _isPollingOnly))
            {
                return;
            }

            DisposeWatcher();

            var settings = _getSyncOptions();
            var baseDelayMs = Math.Max(50, settings.InitialRetryDelayMs);
            var nextDelay = delay ?? TimeSpan.FromMilliseconds(Math.Min(settings.MaxRetryDelayMs, baseDelayMs * Math.Pow(2, Math.Max(0, _restartAttempts++))));

            _restartTimer?.Dispose();
            _restartTimer = new System.Threading.Timer(_ =>
            {
                var restarted = false;
                try
                {
                    lock (_sync)
                    {
                        if (_disposed || Volatile.Read(ref _isPollingOnly))
                        {
                            return;
                        }

                        CancelRestartTimer();
                        DisposeWatcher();
                        restarted = TryStartWatcher(_getSyncOptions());
                    }

                    if (restarted)
                    {
                        _logger.LogInformation(LogText.Get("WatcherRestarted"), _restartAttempts);
                        NotifyEventsLost("WatcherRestarted");
                    }
                    else
                    {
                        ScheduleRestart();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, LogText.Get("WatcherRestartFailed"));
                    ScheduleRestart();
                }
            }, null, nextDelay, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeWatcher();
            CancelRestartTimer();
        }

        _events.Writer.TryComplete();
        _disposeCts.Cancel();
        try
        {
            _dispatcher.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        _disposeCts.Dispose();
    }

    private void DisposeWatcher()
    {
        if (_watcher is null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, LogText.Get("WatcherStopFailed"));
        }

        DetachHandlers(_watcher);
        _watcher.Dispose();
        _watcher = null;
    }

    private void CancelRestartTimer()
    {
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    private void DetachHandlers(FileSystemWatcher watcher)
    {
        if (_onCreatedHandler is not null) watcher.Created -= _onCreatedHandler;
        if (_onChangedHandler is not null) watcher.Changed -= _onChangedHandler;
        if (_onRenamedHandler is not null) watcher.Renamed -= _onRenamedHandler;
        if (_onErrorHandler is not null) watcher.Error -= _onErrorHandler;
        if (_onDeletedHandler is not null) watcher.Deleted -= _onDeletedHandler;

        _onCreatedHandler = null;
        _onChangedHandler = null;
        _onRenamedHandler = null;
        _onDeletedHandler = null;
        _onErrorHandler = null;
    }
}
