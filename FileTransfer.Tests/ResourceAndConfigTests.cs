using System.Diagnostics.Metrics;

namespace FileTransfer.Tests;

public class ResourceAndConfigTests
{
    [Theory]
    [InlineData(10_000)]
    [InlineData(100_000)]
    public async Task R1_R2_R3_SteadyStateReconciliation_ZeroStatsZeroReadsZeroSchedulerState(int count)
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var now = DateTime.UtcNow;

        var srcEntries = new (string Path, long Length, DateTime LastWriteUtc)[count];
        var dstEntries = new (string Path, long Length, DateTime LastWriteUtc)[count];
        for (var i = 0; i < count; i++)
        {
            var name = $"file_{i:D5}.tif";
            srcEntries[i] = (Path.Combine(source, name), 4096, now);
            dstEntries[i] = (Path.Combine(target, name), 4096, now);
        }

        var fs = new FaultyFs();
        fs.SetVirtualListing(source, srcEntries);
        fs.SetVirtualListing(target, dstEntries);

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            TargetMode = TargetMode.FirstAvailable,
            FileExtensions = [".tif"],
            SkipInitialScan = false,
            MaxReconciliationFilesPerRun = count,
            MaxReconciliationDurationMs = 30_000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var mapper = new PathMapper(settings, logger, new PathTemplateRenderer());
        using var meter = new Meter("Test.R1R2R3");
        using var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => mapper,
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("r.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("s.journal")),
            remoteFs: fs,
            ioGuard: guard);

        using var reconciler = new ReconciliationManager(
            logger,
            () => settings,
            coordinator.TryResolveTargetPath,
            coordinator.RequestCopy,
            health,
            new InitialScanSkipStateStore(logger, temp.GetPath("s.journal")),
            () => { },
            fs,
            guard);

        await reconciler.RunOnceForTestAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, fs.StatCount);
        Assert.Equal(0, fs.OpenReadCount);
        Assert.Equal(0, fs.BytesRead);
        Assert.True(fs.ListCount <= 2);
        Assert.Equal(0, coordinator.Scheduler.StateCount);
    }

    [Fact]
    public async Task R4_StagingCopy_ReadsSourceExactlyOnce()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        const long payloadLength = 100 * 1024 * 1024;
        var sourceFile = Path.Combine(source, "data.tif");
        using (var input = File.Create(sourceFile))
        {
            input.SetLength(payloadLength);
        }

        var fs = new FaultyFs();
        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            CopyBufferSize = 65536
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var copier = new StagingFileCopier(logger, null, fs, guard, new ActiveTmpRegistry());

        var info = new FileInfo(sourceFile);
        var staging = PathHelper.BuildStagingPath(Path.Combine(target, "data.tif"));
        await copier.CopyAsync(sourceFile, new SourceFileStamp(info.Length, info.LastWriteTimeUtc), staging, settings, TestContext.Current.CancellationToken);

        Assert.Equal(payloadLength, fs.BytesRead);
        Assert.Equal(payloadLength, fs.BytesWritten);
        Assert.Equal(1, fs.OpenReadCount);
    }

    [Fact]
    public async Task R5_EventStorm_CoalescesPerPathWithoutIo()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [temp.CreateDir("dst")],
            FileExtensions = [".txt"],
            CoalesceMs = 100
        };

        var signals = 0;
        using var watcher = new FileWatcherManager(
            new ListLogger(),
            () => settings,
            (_, _, _) => Interlocked.Increment(ref signals),
            _ => { });

        for (var burst = 0; burst < 100; burst++)
        {
            for (var p = 0; p < 50; p++)
            {
                watcher.InjectEventForTest(FileChangeKind.Changed, Path.Combine(source, $"p{p:D2}.txt"));
            }
        }

        await AsyncAssert.WaitForConditionAsync(() => Volatile.Read(ref signals) >= 50, TimeSpan.FromSeconds(3));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.True(Volatile.Read(ref signals) <= 150, $"Expected coalesced signals <= 150, got {signals}");
    }

    [Fact]
    public void G5_D2_D3_ConfigCompatibility_WarnsOnDeprecatedKeysAndHashDowngrade()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rules:0:Id"] = "compat",
                ["Rules:0:SourceRoots:0"] = source,
                ["Rules:0:TargetRoots:0"] = target,
                ["Rules:0:VerificationMode"] = "Hash",
                ["Rules:0:BufferSize"] = "65536",
                ["Rules:0:OperationTimeoutMs"] = "120000",
                ["Rules:0:VerifyAfterCopy"] = "true",
                ["Rules:0:ReadySignal:RequireReadable"] = "true"
            })
            .Build();

        var loaded = SyncOptions.LoadFromConfiguration(config);
        Assert.Single(loaded);
        Assert.True(loaded[0].SkipInitialScan);

        var logger = new ListLogger();
        Assert.True(loaded[0].TryPrepare(logger, new PathTemplateRenderer(), out var prepared));
        Assert.Equal(ComparisonMode.LengthAndTimestamp, prepared.ComparisonMode);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Hash"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("bufferSize"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("operationTimeoutMs"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("readySignal.requireReadable"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("verifyAfterCopy"));
        Assert.Equal(262144, prepared.CopyBufferSize);
        Assert.Equal(30000, prepared.CopyStallTimeoutMs);
    }

    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact(Skip = "Requires Linux path semantics.", SkipUnless = nameof(IsLinux))]
    public void LinuxNetworkMountDetection_DisablesWatcherInAutoMode()
    {
        const string fakeMounts = """
            /dev/sda1 / ext4 rw,relatime 0 0
            //nas01/share /mnt/smb cifs rw,relatime 0 0
            nas02:/export /mnt/nfs nfs4 rw,relatime 0 0
            """;

        Assert.True(FileWatcherManager.IsNetworkPath("/mnt/smb/inbox", _ => fakeMounts));
        Assert.True(FileWatcherManager.IsNetworkPath("/mnt/nfs/data", _ => fakeMounts));
        Assert.False(FileWatcherManager.IsNetworkPath("/var/local/inbox", _ => fakeMounts));

        var autoNetwork = new SyncOptions { SourceRoot = "/mnt/smb/inbox", Watcher = WatcherMode.Auto };
        var forcedOn = new SyncOptions { SourceRoot = "/mnt/smb/inbox", Watcher = WatcherMode.On };
        var forcedOff = new SyncOptions { SourceRoot = "/var/local/inbox", Watcher = WatcherMode.Off };

        Assert.True(FileWatcherManager.ShouldUsePollingOnly(autoNetwork, _ => fakeMounts));
        Assert.False(FileWatcherManager.ShouldUsePollingOnly(forcedOn, _ => fakeMounts));
        Assert.True(FileWatcherManager.ShouldUsePollingOnly(forcedOff, _ => fakeMounts));
    }

    [Fact]
    public void UncPath_UsesPollingInAutoModeAndRespectsWatcherOverrides()
    {
        const string source = @"\\nas01\share\inbox";
        var settings = new SyncOptions { SourceRoot = source, Watcher = WatcherMode.Auto };

        Assert.True(FileWatcherManager.IsNetworkPath(source));
        Assert.True(FileWatcherManager.ShouldUsePollingOnly(settings));

        settings.Watcher = WatcherMode.On;
        Assert.False(FileWatcherManager.ShouldUsePollingOnly(settings));

        settings.Watcher = WatcherMode.Off;
        Assert.True(FileWatcherManager.ShouldUsePollingOnly(settings));
    }
}
