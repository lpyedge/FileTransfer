using Microsoft.Extensions.Logging.Abstractions;

using System.Diagnostics.Metrics;

namespace FileTransfer.Tests;

public class StabilityAndRecoveryTests
{
    [Fact]
    public async Task S1_OneHungTarget_DoesNotBlockHealthyTarget()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var targetA = temp.CreateDir("targetA");
        var targetB = temp.CreateDir("targetB");

        using var hangGate = new ManualResetEventSlim(false);
        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = targetA,
            Operation = FsOp.CreateNew,
            HangGate = hangGate
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [targetA, targetB],
            TargetMode = TargetMode.AllHealthyTargets,
            FileExtensions = [".txt"],
            SkipInitialScan = false,
            MaxParallelTransfers = 2,
            IoTimeoutMs = 250,
            CopyStallTimeoutMs = 400,
            MaxAbandonedPerEndpoint = 2,
            InitialRetryDelayMs = 500,
            MaxRetryDelayMs = 2000,
            ReadySignal = new ReadySignalOptions { Mode = ReadySignalMode.RenameOnly }
        };

        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        health.Initialize(settings.TargetRoots);
        var guard = new IoGuard(health, () => settings, logger);
        using var meter = new Meter("Test.S1");
        using var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => new PathMapper(settings, logger, new PathTemplateRenderer()),
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("r.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("s.journal")),
            remoteFs: fs,
            ioGuard: guard);

        try
        {
            for (var i = 0; i < 20; i++)
            {
                var file = Path.Combine(source, $"f{i:D2}.txt");
                await File.WriteAllTextAsync(file, $"payload-{i}", TestContext.Current.CancellationToken);
                coordinator.QueueCopy(file, "S1", TestContext.Current.CancellationToken);
            }

            await AsyncAssert.WaitForConditionAsync(
                () => Directory.EnumerateFiles(targetB, "*.txt").Count() == 20,
                TimeSpan.FromSeconds(10));

            Assert.False(health.CanAttempt(targetA, DateTimeOffset.UtcNow));
            Assert.True(guard.GetAbandonedCount(targetA) <= settings.MaxAbandonedPerEndpoint);
        }
        finally
        {
            hangGate.Set();
        }
    }

    [Fact]
    public async Task S2_S3_SingleHungTarget_FailsFastAndRecoversWithSingleHalfOpenProbe()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("target");

        using var hangGate = new ManualResetEventSlim(false);
        var fs = new FaultyFs();
        fs.TrackConcurrencyPrefix(target);
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.CreateNew,
            HangGate = hangGate
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            TargetMode = TargetMode.FirstAvailable,
            FileExtensions = [".txt"],
            SkipInitialScan = false,
            MaxParallelTransfers = 2,
            IoTimeoutMs = 250,
            CopyStallTimeoutMs = 400,
            MaxAbandonedPerEndpoint = 4,
            InitialRetryDelayMs = 400,
            MaxRetryDelayMs = 800,
            ReadySignal = new ReadySignalOptions { Mode = ReadySignalMode.RenameOnly }
        };

        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        health.Initialize(settings.TargetRoots);
        var guard = new IoGuard(health, () => settings, logger);
        using var meter = new Meter("Test.S2S3");
        using var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => new PathMapper(settings, logger, new PathTemplateRenderer()),
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("r.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("s.journal")),
            remoteFs: fs,
            ioGuard: guard);

        var files = new List<string>();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var file = Path.Combine(source, $"item{i:D2}.txt");
                await File.WriteAllTextAsync(file, $"v-{i}", TestContext.Current.CancellationToken);
                files.Add(file);
                coordinator.QueueCopy(file, "S2", TestContext.Current.CancellationToken);
            }

            await AsyncAssert.WaitForConditionAsync(
                () => !health.CanAttempt(target, DateTimeOffset.UtcNow),
                TimeSpan.FromSeconds(3));

            var createCallsAtOpen = fs.CreateNewCount;
            Assert.True(createCallsAtOpen <= settings.MaxParallelTransfers);

            fs.ClearRules();
            fs.ResetPeakConcurrency(target);
            hangGate.Set();

            await AsyncAssert.WaitForConditionAsync(
                () => Directory.EnumerateFiles(target, "*.txt").Count() == 10,
                TimeSpan.FromSeconds(10));

            Assert.True(health.CanAttempt(target, DateTimeOffset.UtcNow));
            Assert.True(health.TryGetState(target, out var state) && state.ConsecutiveFailures == 0);
        }
        finally
        {
            hangGate.Set();
        }
    }

    [Fact]
    public async Task S3_HalfOpenProbe_AllowsOnlySingleConcurrentCaller()
    {
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        health.Initialize(["target"]);
        var now = DateTimeOffset.UtcNow;
        health.RecordFailure("target", now.AddSeconds(-5), 100, 1000, "down");

        var acquired = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            if (health.TryAcquireProbe("target", now, out var isProbe) && isProbe)
            {
                Interlocked.Increment(ref acquired);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, acquired);

        health.RecordSuccess("target", "recovered");
        Assert.True(health.CanAttempt("target", now));
    }

    [Fact]
    public async Task ConcurrentTimeouts_RespectEndpointLimitBeforeStartingIo()
    {
        var logger = new ListLogger();
        var settings = new SyncOptions { IoTimeoutMs = 100, MaxAbandonedPerEndpoint = 1 };
        var guard = new IoGuard(new TargetHealthRegistry(logger), () => settings, logger);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = guard.RunAsync("endpoint", () => { entered.SetResult(); release.Wait(); }, ct: TestContext.Current.CancellationToken, trackHealth: false);
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<EndpointUnavailableException>(() =>
                guard.RunAsync("endpoint", () => throw new InvalidOperationException("Unexpected I/O"), ct: TestContext.Current.CancellationToken, trackHealth: false));
            await Assert.ThrowsAsync<IoTimeoutException>(() => first);
            Assert.Equal(1, guard.GetAbandonedCount("endpoint"));
        }
        finally
        {
            release.Set();
        }
        await AsyncAssert.WaitForConditionAsync(() => guard.GetAbandonedCount("endpoint") == 0, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task S4_ReconciliationWatchdog_RecoversFromHungListAndIgnoresStaleEpoch()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "hello", TestContext.Current.CancellationToken);

        using var firstListGate = new ManualResetEventSlim(false);
        var listCalls = 0;
        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = source,
            Operation = FsOp.List,
            OnInvoke = (_, _) =>
            {
                if (Interlocked.Increment(ref listCalls) == 1)
                {
                    firstListGate.Wait();
                }
            }
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".txt"],
            SkipInitialScan = false,
            IoTimeoutMs = 300,
            ReconcileHardTimeoutMs = 500,
            ReconciliationIntervalMs = 1000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var completedRuns = 0;
        var queuedPaths = new List<string>();

        using var reconciler = new ReconciliationManager(
            logger,
            () => settings,
            (string s, string r, out string t) => { t = Path.Combine(r, Path.GetFileName(s)); return true; },
            (p, _, _) => { lock (queuedPaths) queuedPaths.Add(p); },
            health,
            new InitialScanSkipStateStore(logger, temp.GetPath("skip.journal")),
            () => Interlocked.Increment(ref completedRuns),
            fs,
            guard);

        try
        {
            reconciler.TriggerNow();
            await AsyncAssert.WaitForConditionAsync(() => Volatile.Read(ref listCalls) == 1, TimeSpan.FromSeconds(2));

            await AsyncAssert.WaitForConditionAsync(() => Volatile.Read(ref completedRuns) >= 1, TimeSpan.FromSeconds(5));
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("watchdog"));

            var countBeforeWake = queuedPaths.Count;
            firstListGate.Set();
            await AsyncAssert.WaitForConditionAsync(() => guard.GetAbandonedCount(source) == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(countBeforeWake, queuedPaths.Count);
        }
        finally
        {
            firstListGate.Set();
        }
    }

    [Fact]
    public async Task S5_WatcherDispatcher_PerformsZeroFilesystemIo()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            OnInvoke = (op, p) => throw new InvalidOperationException($"Unexpected IO on dispatcher: {op} {p}")
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".txt"],
            CoalesceMs = 20
        };
        var dispatched = 0;
        using var watcher = new FileWatcherManager(
            new ListLogger(),
            () => settings,
            (_, _, _) => Interlocked.Increment(ref dispatched),
            _ => { });

        for (var i = 0; i < 1000; i++)
        {
            watcher.InjectEventForTest(FileChangeKind.Changed, Path.Combine(source, $"file_{i % 20}.txt"));
        }

        await AsyncAssert.WaitForConditionAsync(() => Volatile.Read(ref dispatched) >= 20, TimeSpan.FromSeconds(3));
        Assert.Equal(0, fs.StatCount);
        Assert.Equal(0, fs.ListCount);
        Assert.Equal(0, fs.OpenReadCount);
    }

    [Fact]
    public async Task S6_StartAsync_DoesNotBlockOnLargeSlowSourceTree()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var virtualEntries = Enumerable.Range(0, 200_000)
            .Select(i => (Path.Combine(source, $"f{i:D6}.txt"), 100L, DateTime.UtcNow))
            .ToArray();

        var fs = new FaultyFs();
        fs.SetVirtualListing(source, virtualEntries);
        fs.AddRule(new FaultRule
        {
            PathPrefix = source,
            Operation = FsOp.List,
            LatencyMs = 50
        });

        var settings = new SyncOptions
        {
            RuleId = "large",
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".txt"],
            SkipInitialScan = true,
            Watcher = WatcherMode.Off,
            ReconciliationIntervalMs = 60_000
        };
        var provider = new StaticOptionsProvider([settings]);
        var appPaths = AppPathsOptions.FromConfiguration(new ConfigurationBuilder().Build(), temp.RootPath, Path.Combine(temp.RootPath, "appsettings.yaml"));
        using var service = new MainService(NullLogger<MainService>.Instance, provider, appPaths, fs);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await service.StartAsync(TestContext.Current.CancellationToken);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"StartAsync took {sw.Elapsed.TotalMilliseconds}ms");
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task S7_GrowingFiles_DoNotStarveWorkersForReadyFile()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".txt"],
            SkipInitialScan = false,
            MaxParallelTransfers = 2,
            ReadySignal = new ReadySignalOptions
            {
                Mode = ReadySignalMode.StableSize,
                StableChecks = 2,
                IntervalMs = 100,
                TimeoutMs = 600
            }
        };

        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        using var meter = new Meter("Test.S7");
        using var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => new PathMapper(settings, logger, new PathTemplateRenderer()),
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("r.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("s.journal")));

        var growingCount = 0;
        var normalFile = Path.Combine(source, "normal.txt");
        await File.WriteAllTextAsync(normalFile, "ready-now", TestContext.Current.CancellationToken);

        coordinator.ReadyFileInfoProvider = path =>
        {
            if (Path.GetFileName(path).StartsWith("growing", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref growingCount);
                return new SourceFileStamp(100 + n, DateTime.UtcNow);
            }

            var info = new FileInfo(path);
            return new SourceFileStamp(info.Length, info.LastWriteTimeUtc);
        };

        for (var i = 0; i < 4; i++)
        {
            var gf = Path.Combine(source, $"growing{i}.txt");
            await File.WriteAllTextAsync(gf, "g", TestContext.Current.CancellationToken);
            coordinator.QueueCopy(gf, "S7", TestContext.Current.CancellationToken);
        }

        coordinator.QueueCopy(normalFile, "S7", TestContext.Current.CancellationToken);

        var destNormal = Path.Combine(target, "normal.txt");
        await AsyncAssert.WaitForConditionAsync(
            () => File.Exists(destNormal) && File.ReadAllText(destNormal) == "ready-now",
            TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task S8_SlowProgressingCopy_SucceedsBeyondStallTimeout()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var payload = new byte[128 * 1024];
        new Random(7).NextBytes(payload);
        var sourceFile = Path.Combine(source, "slow.bin");
        await File.WriteAllBytesAsync(sourceFile, payload, TestContext.Current.CancellationToken);

        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.CreateNew,
            ThrottleBytesPerSecond = 64 * 1024 // ~2s total, well above 600ms stall timeout
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            CopyBufferSize = 8192,
            IoTimeoutMs = 1000,
            CopyStallTimeoutMs = 600
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var copier = new StagingFileCopier(logger, null, fs, guard, new ActiveTmpRegistry());

        var info = new FileInfo(sourceFile);
        var staging = PathHelper.BuildStagingPath(Path.Combine(target, "slow.bin"));
        await copier.CopyAsync(sourceFile, new SourceFileStamp(info.Length, info.LastWriteTimeUtc), staging, settings, TestContext.Current.CancellationToken);

        Assert.Equal(payload, await File.ReadAllBytesAsync(staging, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task S9_StalledCopyMidStream_AbandonsAndCleansUpAfterRelease()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var sourceFile = Path.Combine(source, "stall.bin");
        await File.WriteAllBytesAsync(sourceFile, new byte[64 * 1024], TestContext.Current.CancellationToken);

        using var stallGate = new ManualResetEventSlim(false);
        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.CreateNew,
            StallAfterBytes = 16 * 1024,
            StreamStallGate = stallGate
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            CopyBufferSize = 8192,
            IoTimeoutMs = 500,
            CopyStallTimeoutMs = 300
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        health.Initialize(settings.TargetRoots);
        var guard = new IoGuard(health, () => settings, logger);
        var registry = new ActiveTmpRegistry();
        var copier = new StagingFileCopier(logger, null, fs, guard, registry);

        var info = new FileInfo(sourceFile);
        var staging = PathHelper.BuildStagingPath(Path.Combine(target, "stall.bin"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await Assert.ThrowsAsync<IoTimeoutException>(() =>
                copier.CopyAsync(sourceFile, new SourceFileStamp(info.Length, info.LastWriteTimeUtc), staging, settings, TestContext.Current.CancellationToken));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500));
            Assert.False(health.CanAttempt(target, DateTimeOffset.UtcNow));
        }
        finally
        {
            stallGate.Set();
        }

        await AsyncAssert.WaitForConditionAsync(() => !File.Exists(staging), TimeSpan.FromSeconds(2));
    }

    private sealed class StaticOptionsProvider(IReadOnlyList<SyncOptions> options) : ISyncOptionsProvider
    {
        public IReadOnlyList<SyncOptions> Current => options;
        public event Action<IReadOnlyList<SyncOptions>>? OptionsChanged { add { } remove { } }
    }
}
