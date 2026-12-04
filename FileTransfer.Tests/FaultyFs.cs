using System.Collections.Concurrent;

namespace FileTransfer.Tests;

internal enum FsOp
{
    Stat,
    DirectoryExists,
    List,
    CreateDirectory,
    OpenRead,
    CreateNew,
    SetLastWriteTimeUtc,
    Move,
    Delete
}

internal sealed class FaultRule
{
    public string PathPrefix { get; init; } = string.Empty;
    public FsOp? Operation { get; init; }
    public int LatencyMs { get; init; }
    public ManualResetEventSlim? HangGate { get; init; }
    public Func<int, Exception?>? ThrowFactory { get; init; }
    public long? ThrowAfterBytes { get; init; }
    public long? StallAfterBytes { get; init; }
    public ManualResetEventSlim? StreamStallGate { get; init; }
    public int? ThrottleBytesPerSecond { get; init; }
    public Action<FsOp, string>? OnInvoke { get; init; }
    public int MatchCount;
}

internal sealed class FaultyFs : IRemoteFs
{
    private readonly IRemoteFs _inner;
    private readonly List<FaultRule> _rules = new();
    private readonly object _ruleSync = new();
    private readonly ConcurrentDictionary<FsOp, long> _opCounts = new();
    private readonly ConcurrentDictionary<string, int> _activeByPrefix = new(PathKeyComparer.Comparer);
    private readonly ConcurrentDictionary<string, int> _peakByPrefix = new(PathKeyComparer.Comparer);
    private readonly ConcurrentDictionary<string, IReadOnlyList<(string Path, long Length, DateTime LastWriteUtc)>> _virtualListings = new(PathKeyComparer.Comparer);
    private readonly ConcurrentDictionary<string, bool> _virtualDirs = new(PathKeyComparer.Comparer);

    private long _bytesRead;
    private long _bytesWritten;

    public FaultyFs(IRemoteFs? inner = null)
    {
        _inner = inner ?? PhysicalFs.Instance;
    }

    public long StatCount => GetCount(FsOp.Stat);
    public long ListCount => GetCount(FsOp.List);
    public long OpenReadCount => GetCount(FsOp.OpenRead);
    public long CreateNewCount => GetCount(FsOp.CreateNew);
    public long MoveCount => GetCount(FsOp.Move);
    public long DeleteCount => GetCount(FsOp.Delete);
    public long BytesRead => Interlocked.Read(ref _bytesRead);
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);

    public long GetCount(FsOp op) => _opCounts.TryGetValue(op, out var c) ? c : 0;

    public void ResetCounts()
    {
        _opCounts.Clear();
        Interlocked.Exchange(ref _bytesRead, 0);
        Interlocked.Exchange(ref _bytesWritten, 0);
    }

    public void AddRule(FaultRule rule)
    {
        lock (_ruleSync)
        {
            _rules.Add(rule);
        }
    }

    public void ClearRules()
    {
        lock (_ruleSync)
        {
            _rules.Clear();
        }
    }

    public void SetVirtualListing(string dir, IReadOnlyList<(string Path, long Length, DateTime LastWriteUtc)> entries)
    {
        _virtualDirs[dir] = true;
        _virtualListings[dir] = entries;
    }

    public void TrackConcurrencyPrefix(string prefix)
    {
        _activeByPrefix.TryAdd(prefix, 0);
        _peakByPrefix.TryAdd(prefix, 0);
    }

    public int GetPeakConcurrency(string prefix) =>
        _peakByPrefix.TryGetValue(prefix, out var peak) ? peak : 0;

    public void ResetPeakConcurrency(string prefix) =>
        _peakByPrefix[prefix] = 0;

    public FsStamp? Stat(string path) =>
        Execute(FsOp.Stat, path, () => _inner.Stat(path));

    public bool DirectoryExists(string dir) =>
        Execute(FsOp.DirectoryExists, dir, () =>
            _virtualDirs.ContainsKey(dir) || _inner.DirectoryExists(dir));

    public IEnumerable<(string Path, long Length, DateTime LastWriteUtc)> List(string dir, bool recurse) =>
        Execute(FsOp.List, dir, () =>
            _virtualListings.TryGetValue(dir, out var virtualList)
                ? virtualList
                : _inner.List(dir, recurse).ToArray());

    public void CreateDirectory(string dir) =>
        Execute(FsOp.CreateDirectory, dir, () =>
        {
            _inner.CreateDirectory(dir);
            return true;
        });

    public Stream OpenRead(string path, int bufferSize = 262144) =>
        Execute(FsOp.OpenRead, path, () =>
        {
            var stream = _inner.OpenRead(path, bufferSize);
            var rule = FindMatchingRule(FsOp.OpenRead, path);
            return new InstrumentedStream(stream, isWrite: false, rule, this);
        });

    public Stream CreateNew(string path, int bufferSize = 262144) =>
        Execute(FsOp.CreateNew, path, () =>
        {
            var stream = _inner.CreateNew(path, bufferSize);
            var rule = FindMatchingRule(FsOp.CreateNew, path);
            return new InstrumentedStream(stream, isWrite: true, rule, this);
        });

    public void SetLastWriteTimeUtc(string path, DateTime lastWriteUtc) =>
        Execute(FsOp.SetLastWriteTimeUtc, path, () =>
        {
            _inner.SetLastWriteTimeUtc(path, lastWriteUtc);
            return true;
        });

    public void Move(string from, string to, bool overwrite) =>
        Execute(FsOp.Move, to, () =>
        {
            _inner.Move(from, to, overwrite);
            return true;
        });

    public void Delete(string path) =>
        Execute(FsOp.Delete, path, () =>
        {
            _inner.Delete(path);
            return true;
        });

    private T Execute<T>(FsOp op, string path, Func<T> action)
    {
        _opCounts.AddOrUpdate(op, 1, static (_, c) => c + 1);
        var trackedPrefix = FindTrackedPrefix(path);
        if (trackedPrefix is not null)
        {
            var current = _activeByPrefix.AddOrUpdate(trackedPrefix, 1, static (_, c) => c + 1);
            _peakByPrefix.AddOrUpdate(trackedPrefix, current, (_, peak) => Math.Max(peak, current));
        }

        try
        {
            var rule = FindMatchingRule(op, path);
            if (rule is not null)
            {
                var callNum = Interlocked.Increment(ref rule.MatchCount);
                rule.OnInvoke?.Invoke(op, path);

                if (rule.LatencyMs > 0)
                {
                    Thread.Sleep(rule.LatencyMs);
                }

                if (rule.HangGate is not null)
                {
                    rule.HangGate.Wait();
                }

                var ex = rule.ThrowFactory?.Invoke(callNum);
                if (ex is not null)
                {
                    throw ex;
                }
            }

            return action();
        }
        finally
        {
            if (trackedPrefix is not null)
            {
                _activeByPrefix.AddOrUpdate(trackedPrefix, 0, static (_, c) => Math.Max(0, c - 1));
            }
        }
    }

    private string? FindTrackedPrefix(string path)
    {
        foreach (var prefix in _activeByPrefix.Keys)
        {
            if (PathKeyComparer.StartsWith(path, prefix))
            {
                return prefix;
            }
        }

        return null;
    }

    private FaultRule? FindMatchingRule(FsOp op, string path)
    {
        lock (_ruleSync)
        {
            foreach (var rule in _rules)
            {
                if (rule.Operation is not null && rule.Operation != op)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(rule.PathPrefix) && !PathKeyComparer.StartsWith(path, rule.PathPrefix))
                {
                    continue;
                }

                return rule;
            }
        }

        return null;
    }

    private sealed class InstrumentedStream : Stream
    {
        private readonly Stream _inner;
        private readonly bool _isWrite;
        private readonly FaultRule? _rule;
        private readonly FaultyFs _owner;
        private long _transferred;

        public InstrumentedStream(Stream inner, bool isWrite, FaultRule? rule, FaultyFs owner)
        {
            _inner = inner;
            _isWrite = isWrite;
            _rule = rule;
            _owner = owner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            OnBytesTransferred(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            await OnBytesTransferredAsync(read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            OnBytesTransferred(count);
            _inner.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await OnBytesTransferredAsync(count, cancellationToken).ConfigureAwait(false);
            await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }

        private void OnBytesTransferred(int count)
        {
            if (count <= 0) return;
            var total = Interlocked.Add(ref _transferred, count);
            if (_isWrite) Interlocked.Add(ref _owner._bytesWritten, count);
            else Interlocked.Add(ref _owner._bytesRead, count);

            if (_rule?.ThrowAfterBytes is long throwAt && total >= throwAt)
            {
                throw new IOException($"Injected IO error after {total} bytes.");
            }

            if (_rule?.StallAfterBytes is long stallAt && total >= stallAt && _rule.StreamStallGate is not null)
            {
                _rule.StreamStallGate.Wait();
            }
        }

        private async Task OnBytesTransferredAsync(int count, CancellationToken ct)
        {
            if (count <= 0) return;
            var total = Interlocked.Add(ref _transferred, count);
            if (_isWrite) Interlocked.Add(ref _owner._bytesWritten, count);
            else Interlocked.Add(ref _owner._bytesRead, count);

            if (_rule?.ThrottleBytesPerSecond is int bps && bps > 0)
            {
                var delayMs = (int)Math.Ceiling(count * 1000.0 / bps);
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }

            if (_rule?.ThrowAfterBytes is long throwAt && total >= throwAt)
            {
                throw new IOException($"Injected IO error after {total} bytes.");
            }

            if (_rule?.StallAfterBytes is long stallAt && total >= stallAt && _rule.StreamStallGate is not null)
            {
                await Task.Run(() => _rule.StreamStallGate.Wait()).ConfigureAwait(false);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
