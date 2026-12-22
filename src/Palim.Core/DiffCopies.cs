namespace Palim.Core;

// Keep this object alive until the viewer closes. Neutral extensions avoid
// turning a preserved executable or shortcut into a launchable temp file.
public sealed class DiffCopies : IDisposable
{
    private readonly string directory;
    private readonly List<FileStream> copies = [];
    private bool disposed;
    public string PastPath => Path.Combine(directory, "past.tmp");
    public string CurrentPath => Path.Combine(directory, "current.tmp");

    private DiffCopies()
    {
        PathSafety.EnsureNoLinks(Path.GetTempPath());
        directory = Directory.CreateTempSubdirectory("palim-").FullName;
    }

    public static async Task<DiffCopies> CreateAsync(string pastPath, string currentPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var past = FileDiff.Open(pastPath);
        using var current = FileDiff.Open(currentPath);
        var pair = new DiffCopies();
        try
        {
            await pair.CopyAsync(past, pair.PastPath, token).ConfigureAwait(false);
            await pair.CopyAsync(current, pair.CurrentPath, token).ConfigureAwait(false);
            return pair;
        }
        catch
        {
            pair.Dispose();
            throw;
        }
    }

    private async Task CopyAsync(Stream source, string path, CancellationToken token)
    {
        PathSafety.EnsureNoLinks(path);
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        try
        {
            using (output) await source.CopyToAsync(output, token).ConfigureAwait(false);
            PathSafety.EnsureSingleLinkForWrite(path);
            File.SetAttributes(path, FileAttributes.ReadOnly);
            copies.Add(FileDiff.Open(path)); // Deny writes and replacement on Windows while in use.
        }
        catch
        {
            Remove(path);
            throw;
        }
    }

    private static void Remove(string path)
    {
        try
        {
            PathSafety.EnsureSingleLinkForWrite(path);
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var copy in copies)
        {
            try
            {
                // A Unix viewer can replace even an open read-only file.
                PathSafety.EnsureSingleLinkForWrite(copy.Name);
                var info = new FileInfo(copy.Name);
                if (!info.IsReadOnly || info.Length != copy.Length
                    || info.LastWriteTimeUtc != File.GetLastWriteTimeUtc(copy.SafeFileHandle)) continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            finally { copy.Dispose(); }
            Remove(copy.Name);
        }
        copies.Clear();
        try
        {
            PathSafety.EnsureNoLinks(directory);
            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
