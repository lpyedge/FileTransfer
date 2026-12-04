internal sealed class SourceChangedException : IOException
{
    public SourceChangedException(string message) : base(message) { }
}

internal readonly record struct StagedCopyResult(SourceFileStamp SourceStamp);

internal interface IStagingFileCopier
{
    Task<StagedCopyResult> CopyAsync(
        string sourcePath,
        SourceFileStamp expectedStamp,
        string stagingPath,
        SyncOptions settings,
        CancellationToken cancellationToken);
}

internal sealed class StagingFileCopier : IStagingFileCopier
{
    private readonly ILogger? _logger;
    private readonly Func<Task>? _afterSourceOpened;
    private readonly IRemoteFs _fs;
    private readonly IoGuard? _ioGuard;
    private readonly ActiveTmpRegistry? _tmpRegistry;

    public StagingFileCopier(
        ILogger? logger = null,
        Func<Task>? afterSourceOpened = null,
        IRemoteFs? fs = null,
        IoGuard? ioGuard = null,
        ActiveTmpRegistry? tmpRegistry = null)
    {
        _logger = logger;
        _afterSourceOpened = afterSourceOpened;
        _fs = fs ?? PhysicalFs.Instance;
        _ioGuard = ioGuard;
        _tmpRegistry = tmpRegistry;
    }

    public async Task<StagedCopyResult> CopyAsync(
        string sourcePath,
        SourceFileStamp expectedStamp,
        string stagingPath,
        SyncOptions settings,
        CancellationToken cancellationToken)
    {
        var sourceEndpoint = string.IsNullOrWhiteSpace(settings.SourceRoot) ? sourcePath : settings.SourceRoot;
        var targetEndpoint = PathHelper.GetContainingRoot(stagingPath, settings.TargetRoots)
            ?? Path.GetDirectoryName(stagingPath)
            ?? stagingPath;
        var bufferSize = Math.Max(4096, settings.CopyBufferSize);
        var stallTimeoutMs = Math.Max(100, settings.CopyStallTimeoutMs);

        Stream? source = null;
        Stream? destination = null;
        byte[]? buffer = null;
        var registered = false;
        var abandoned = false;

        try
        {
            source = await RunAsync(
                sourceEndpoint, () => Task.FromResult(_fs.OpenRead(sourcePath, bufferSize)),
                settings.IoTimeoutMs, trackHealth: false, lateResult: s => source = s).ConfigureAwait(false);

            var length = await RunAsync(
                sourceEndpoint, () => Task.FromResult(source.Length),
                settings.IoTimeoutMs, trackHealth: false).ConfigureAwait(false);
            if (length != expectedStamp.Length)
            {
                throw new SourceChangedException("Source length changed before copying started.");
            }

            if (_afterSourceOpened is not null)
            {
                await _afterSourceOpened().ConfigureAwait(false);
            }

            _tmpRegistry?.Register(stagingPath, targetEndpoint);
            registered = true;
            destination = await RunAsync(
                targetEndpoint, () => Task.FromResult(_fs.CreateNew(stagingPath, bufferSize)),
                settings.IoTimeoutMs, trackHealth: true, lateResult: s => destination = s).ConfigureAwait(false);

            buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            var remaining = expectedStamp.Length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await RunAsync(
                    sourceEndpoint, () => source.ReadAsync(buffer, 0, toRead, cancellationToken),
                    stallTimeoutMs, trackHealth: false).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new SourceChangedException("Source was truncated or replaced during copy.");
                }

                await RunAsync(targetEndpoint, async () =>
                {
                    await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                    return true;
                }, stallTimeoutMs, trackHealth: true).ConfigureAwait(false);
                remaining -= read;
            }

            await RunAsync(targetEndpoint, async () =>
            {
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                await destination.DisposeAsync().ConfigureAwait(false);
                destination = null;
                return true;
            }, stallTimeoutMs, trackHealth: true).ConfigureAwait(false);
            await RunAsync(sourceEndpoint, async () =>
            {
                await source.DisposeAsync().ConfigureAwait(false);
                source = null;
                return true;
            }, stallTimeoutMs, trackHealth: false).ConfigureAwait(false);

            var stagedStamp = await RunAsync(targetEndpoint, () => Task.FromResult(_fs.Stat(stagingPath)),
                settings.IoTimeoutMs, trackHealth: true).ConfigureAwait(false);
            if (stagedStamp is null || stagedStamp.Value.Length != expectedStamp.Length)
            {
                throw new IOException("Staging length verification failed.");
            }

            await RunAsync(targetEndpoint, () =>
            {
                _fs.SetLastWriteTimeUtc(stagingPath, expectedStamp.LastWriteUtc);
                return Task.FromResult(true);
            }, settings.IoTimeoutMs, trackHealth: true).ConfigureAwait(false);
            ReturnBuffer();
            return new StagedCopyResult(expectedStamp);
        }
        catch
        {
            if (!abandoned)
            {
                if (_ioGuard is null)
                {
                    CloseStreams();
                }
                else if (source is not null || destination is not null)
                {
                    // Stream disposal can flush SMB buffers and block just like a write.
                    try
                    {
                        await _ioGuard.RunStreamAsync(
                            destination is not null ? targetEndpoint : sourceEndpoint,
                            () => { CloseStreams(); return Task.FromResult(true); },
                            settings.IoTimeoutMs, CancellationToken.None, trackHealth: false,
                            () => abandoned = true, _ => FinishAbandoned()).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        if (!abandoned)
                        {
                            if (registered)
                            {
                                _tmpRegistry?.MarkPendingDelete(stagingPath, targetEndpoint);
                            }
                            ReturnBuffer();
                            throw;
                        }
                    }
                }

                if (!abandoned)
                {
                    ReturnBuffer();
                    if (registered)
                    {
                        await TryDeleteAsync(stagingPath, targetEndpoint, settings).ConfigureAwait(false);
                    }
                }
            }

            throw;
        }

        Task<T> RunAsync<T>(string endpoint, Func<Task<T>> operation, int timeoutMs, bool trackHealth, Action<T>? lateResult = null) =>
            _ioGuard is null
                ? operation()
                : _ioGuard.RunStreamAsync(endpoint, operation, timeoutMs, cancellationToken, trackHealth,
                    () => abandoned = true,
                    finished =>
                    {
                        if (finished.IsCompletedSuccessfully)
                        {
                            lateResult?.Invoke(finished.Result);
                        }

                        FinishAbandoned();
                    });

        void CloseStreams()
        {
            SafeDispose(destination);
            SafeDispose(source);
            destination = null;
            source = null;
        }

        void ReturnBuffer()
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = null;
            }
        }

        void FinishAbandoned()
        {
            ReturnBuffer();
            CloseStreams();
            if (registered)
            {
                TryDeleteSync(stagingPath, targetEndpoint);
            }
        }
    }

    private async Task TryDeleteAsync(string path, string targetEndpoint, SyncOptions settings)
    {
        try
        {
            if (_ioGuard is not null)
            {
                await _ioGuard.RunAsync(
                    targetEndpoint,
                    () => _fs.Delete(path),
                    Math.Min(settings.IoTimeoutMs, 5000),
                    CancellationToken.None,
                    trackHealth: false).ConfigureAwait(false);
            }
            else
            {
                _fs.Delete(path);
            }

            _tmpRegistry?.Unregister(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _tmpRegistry?.MarkPendingDelete(path, targetEndpoint);
            _logger?.LogWarning(ex, "Could not delete staging file: {StagingPath}", path);
        }
    }

    private void TryDeleteSync(string path, string targetEndpoint)
    {
        try
        {
            _fs.Delete(path);
            _tmpRegistry?.Unregister(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _tmpRegistry?.MarkPendingDelete(path, targetEndpoint);
            _logger?.LogWarning(ex, "Could not delete abandoned staging file: {StagingPath}", path);
        }
    }

    private static void SafeDispose(Stream? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
        catch
        {
        }
    }
}
