using System.Diagnostics.Metrics;

namespace FileTransfer.Tests;

public class StagingFileCleanerTests
{
    [Fact]
    public void OwnedStagingPattern_MatchesOnly32HexTmpNames()
    {
        Assert.True(ActiveTmpRegistry.IsOwnedStagingFileName("report.txt.0123456789abcdef0123456789abcdef.tmp"));
        Assert.True(ActiveTmpRegistry.IsOwnedStagingFileName("a.tif.ABCDEF0123456789abcdef0123456789.tmp"));
        Assert.False(ActiveTmpRegistry.IsOwnedStagingFileName("report.tmp"));
        Assert.False(ActiveTmpRegistry.IsOwnedStagingFileName("c.tif.tmp"));
        Assert.False(ActiveTmpRegistry.IsOwnedStagingFileName("d.tif"));
        Assert.False(ActiveTmpRegistry.IsOwnedStagingFileName("short.012345.tmp"));
    }

    [Fact]
    public async Task T1_CopyMidStreamIoError_DeletesStagingTmpFile()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var sourceFile = Path.Combine(source, "doc.txt");
        await File.WriteAllBytesAsync(sourceFile, new byte[64 * 1024], TestContext.Current.CancellationToken);

        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.CreateNew,
            ThrowAfterBytes = 16 * 1024
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            CopyBufferSize = 8192,
            IoTimeoutMs = 1000,
            CopyStallTimeoutMs = 1000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var registry = new ActiveTmpRegistry();
        var copier = new StagingFileCopier(logger, null, fs, guard, registry);

        var info = new FileInfo(sourceFile);
        var staging = PathHelper.BuildStagingPath(Path.Combine(target, "doc.txt"));
        await Assert.ThrowsAsync<IOException>(() =>
            copier.CopyAsync(sourceFile, new SourceFileStamp(info.Length, info.LastWriteTimeUtc), staging, settings, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.EnumerateFiles(target, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task T2_FailedStagingDelete_StaysPendingAndIsReclaimedByReconciliation()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var sourceFile = Path.Combine(source, "doc.txt");
        await File.WriteAllBytesAsync(sourceFile, new byte[32 * 1024], TestContext.Current.CancellationToken);

        var fs = new FaultyFs();
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.CreateNew,
            ThrowAfterBytes = 8 * 1024
        });
        fs.AddRule(new FaultRule
        {
            PathPrefix = target,
            Operation = FsOp.Delete,
            ThrowFactory = call => call == 1 ? new IOException("SMB disconnect on delete") : null
        });

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".txt"],
            SkipInitialScan = false,
            CopyBufferSize = 4096,
            IoTimeoutMs = 1000,
            CopyStallTimeoutMs = 1000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var registry = new ActiveTmpRegistry();
        var copier = new StagingFileCopier(logger, null, fs, guard, registry);

        var info = new FileInfo(sourceFile);
        var staging = PathHelper.BuildStagingPath(Path.Combine(target, "doc.txt"));
        await Assert.ThrowsAsync<IOException>(() =>
            copier.CopyAsync(sourceFile, new SourceFileStamp(info.Length, info.LastWriteTimeUtc), staging, settings, TestContext.Current.CancellationToken));

        Assert.True(File.Exists(staging));
        Assert.True(registry.IsPendingDelete(staging));

        using var reconciler = new ReconciliationManager(
            logger,
            () => settings,
            (string s, string r, out string t) => { t = Path.Combine(r, Path.GetFileName(s)); return true; },
            (_, _, _) => { },
            health,
            new InitialScanSkipStateStore(logger, temp.GetPath("skip.journal")),
            () => { },
            fs,
            guard,
            registry);

        await reconciler.RunOnceForTestAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(staging));
        Assert.Empty(registry.GetPendingDeletes());
    }

    [Fact]
    public async Task T3_ReconciliationPiggybackCleanup_ReclaimsOnlyUnregisteredExpiredOwnedTmps()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");

        var expiredOrphan = Path.Combine(target, "a.tif.0123456789abcdef0123456789abcdef.tmp");
        var freshOrphan = Path.Combine(target, "b.tif.0123456789abcdef0123456789abcdef.tmp");
        var activeExpired = Path.Combine(target, "active.tif.abcdef0123456789abcdef0123456789.tmp");
        var reportTmp = Path.Combine(target, "report.tmp");
        var shortTmp = Path.Combine(target, "c.tif.tmp");
        var normalFile = Path.Combine(target, "d.tif");

        foreach (var f in new[] { expiredOrphan, freshOrphan, activeExpired, reportTmp, shortTmp, normalFile })
        {
            await File.WriteAllTextAsync(f, "data", TestContext.Current.CancellationToken);
        }

        var oldTime = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(expiredOrphan, oldTime);
        File.SetLastWriteTimeUtc(activeExpired, oldTime);
        File.SetLastWriteTimeUtc(reportTmp, oldTime);
        File.SetLastWriteTimeUtc(shortTmp, oldTime);
        File.SetLastWriteTimeUtc(normalFile, oldTime);

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            SkipInitialScan = false,
            TmpMaxAgeMs = 60_000,
            IoTimeoutMs = 1000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        var guard = new IoGuard(health, () => settings, logger);
        var registry = new ActiveTmpRegistry();
        registry.Register(activeExpired, target);

        using var reconciler = new ReconciliationManager(
            logger,
            () => settings,
            (string s, string r, out string t) => { t = Path.Combine(r, Path.GetFileName(s)); return true; },
            (_, _, _) => { },
            health,
            new InitialScanSkipStateStore(logger, temp.GetPath("skip.journal")),
            () => { },
            PhysicalFs.Instance,
            guard,
            registry);

        await reconciler.RunOnceForTestAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(expiredOrphan));
        Assert.True(File.Exists(freshOrphan));
        Assert.True(File.Exists(activeExpired));
        Assert.True(File.Exists(reportTmp));
        Assert.True(File.Exists(shortTmp));
        Assert.True(File.Exists(normalFile));
    }

    [Fact]
    public async Task T5_GracefulStopCleanup_DeletesTrackedTmpFilesWithinBudget()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var tmpFile = Path.Combine(target, "inprogress.tif.0123456789abcdef0123456789abcdef.tmp");
        await File.WriteAllTextAsync(tmpFile, "partial", TestContext.Current.CancellationToken);

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            SkipInitialScan = false,
            IoTimeoutMs = 1000
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        using var meter = new Meter("Test.T5");
        var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => new PathMapper(settings, logger, new PathTemplateRenderer()),
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("resolved.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("skip.journal")));

        coordinator.TmpRegistry.Register(tmpFile, target);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        coordinator.Dispose();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(tmpFile));
    }

    [Fact]
    public async Task T6_AtomicCommit_NeverExposesPartialDestinationFile()
    {
        using var temp = new TempRoot();
        var source = temp.CreateDir("src");
        var target = temp.CreateDir("dst");
        var payload = new byte[256 * 1024];
        new Random(42).NextBytes(payload);
        var sourceFile = Path.Combine(source, "atomic.tif");
        var destFile = Path.Combine(target, "atomic.tif");
        await File.WriteAllBytesAsync(sourceFile, payload, TestContext.Current.CancellationToken);

        var settings = new SyncOptions
        {
            SourceRoot = source,
            TargetRoots = [target],
            FileExtensions = [".tif"],
            SkipInitialScan = false,
            ReadySignal = new ReadySignalOptions { Mode = ReadySignalMode.RenameOnly },
            CopyBufferSize = 16384
        };
        var logger = new ListLogger();
        var health = new TargetHealthRegistry(logger);
        using var meter = new Meter("Test.T6");
        using var coordinator = new FileTransferCoordinator(
            logger,
            health,
            () => settings,
            () => new PathMapper(settings, logger, new PathTemplateRenderer()),
            meter.CreateCounter<long>("c"),
            meter.CreateCounter<long>("d"),
            new ResolvedTargetPathStateStore(logger, temp.GetPath("resolved.journal")),
            new InitialScanSkipStateStore(logger, temp.GetPath("skip.journal")));

        var sawPartial = false;
        using var observerCts = new CancellationTokenSource();
        var observer = Task.Run(async () =>
        {
            while (!observerCts.IsCancellationRequested)
            {
                if (File.Exists(destFile))
                {
                    var len = new FileInfo(destFile).Length;
                    if (len != payload.Length)
                    {
                        sawPartial = true;
                        break;
                    }
                }

                await Task.Delay(5);
            }
        });

        coordinator.QueueCopy(sourceFile, "T6", TestContext.Current.CancellationToken);
        await AsyncAssert.WaitForConditionAsync(() => File.Exists(destFile) && new FileInfo(destFile).Length == payload.Length, TimeSpan.FromSeconds(5));
        observerCts.Cancel();
        await observer;

        Assert.False(sawPartial);
        Assert.Empty(Directory.EnumerateFiles(target, "*.tmp", SearchOption.AllDirectories));
    }
}
