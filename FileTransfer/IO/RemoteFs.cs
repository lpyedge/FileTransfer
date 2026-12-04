internal readonly record struct FsStamp(long Length, DateTime LastWriteUtc);

internal interface IRemoteFs
{
    FsStamp? Stat(string path);
    bool DirectoryExists(string dir);
    IEnumerable<(string Path, long Length, DateTime LastWriteUtc)> List(string dir, bool recurse);
    void CreateDirectory(string dir);
    Stream OpenRead(string path, int bufferSize = 262144);
    Stream CreateNew(string path, int bufferSize = 262144);
    void SetLastWriteTimeUtc(string path, DateTime lastWriteUtc);
    void Move(string from, string to, bool overwrite);
    void Delete(string path);
}

internal sealed class PhysicalFs : IRemoteFs
{
    public static PhysicalFs Instance { get; } = new();

    public FsStamp? Stat(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        return new FsStamp(info.Length, info.LastWriteTimeUtc);
    }

    public bool DirectoryExists(string dir) =>
        !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir);

    public IEnumerable<(string Path, long Length, DateTime LastWriteUtc)> List(string dir, bool recurse) =>
        new System.IO.Enumeration.FileSystemEnumerable<(string Path, long Length, DateTime LastWriteUtc)>(
            dir,
            static (ref System.IO.Enumeration.FileSystemEntry e) =>
                (e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcDateTime),
            new EnumerationOptions
            {
                RecurseSubdirectories = recurse,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            })
        {
            ShouldIncludePredicate = static (ref System.IO.Enumeration.FileSystemEntry e) => !e.IsDirectory
        };

    public void CreateDirectory(string dir)
    {
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    public Stream OpenRead(string path, int bufferSize = 262144) =>
        new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            Math.Max(4096, bufferSize),
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Stream CreateNew(string path, int bufferSize = 262144) =>
        new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            Math.Max(4096, bufferSize),
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void SetLastWriteTimeUtc(string path, DateTime lastWriteUtc) =>
        File.SetLastWriteTimeUtc(path, lastWriteUtc);

    public void Move(string from, string to, bool overwrite) =>
        File.Move(from, to, overwrite);

    public void Delete(string path) =>
        File.Delete(path);
}
