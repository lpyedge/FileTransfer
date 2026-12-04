internal sealed class ActiveTmpRegistry
{
    internal static readonly Regex OwnedStagingPattern = new(
        @"^.+\.[0-9a-fA-F]{32}\.tmp$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly record struct TmpEntry(DateTime CreatedUtc, string TargetRoot, bool PendingDelete);

    private readonly ConcurrentDictionary<string, TmpEntry> _entries = new(PathKeyComparer.Comparer);

    internal int Count => _entries.Count;

    public static bool IsOwnedStagingFileName(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && OwnedStagingPattern.IsMatch(fileName);

    public void Register(string tmpPath, string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(tmpPath))
        {
            return;
        }

        _entries[tmpPath] = new TmpEntry(DateTime.UtcNow, targetRoot, PendingDelete: false);
    }

    public void Unregister(string tmpPath)
    {
        if (string.IsNullOrWhiteSpace(tmpPath))
        {
            return;
        }

        _entries.TryRemove(tmpPath, out _);
    }

    public void MarkPendingDelete(string tmpPath, string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(tmpPath))
        {
            return;
        }

        _entries.AddOrUpdate(
            tmpPath,
            _ => new TmpEntry(DateTime.UtcNow, targetRoot, PendingDelete: true),
            (_, existing) => existing with { PendingDelete = true });
    }

    public bool IsActive(string tmpPath) =>
        _entries.TryGetValue(tmpPath, out var entry) && !entry.PendingDelete;

    public bool IsPendingDelete(string tmpPath) =>
        _entries.TryGetValue(tmpPath, out var entry) && entry.PendingDelete;

    public IReadOnlyList<(string Path, string TargetRoot)> GetPendingDeletes() =>
        _entries
            .Where(pair => pair.Value.PendingDelete)
            .Select(pair => (pair.Key, pair.Value.TargetRoot))
            .ToArray();

    public IReadOnlyList<(string Path, string TargetRoot)> GetAllTracked() =>
        _entries
            .Select(pair => (pair.Key, pair.Value.TargetRoot))
            .ToArray();
}
