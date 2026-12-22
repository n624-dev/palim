using System.Security.Cryptography;

namespace Palim.Core;

public sealed record FileInventory(IReadOnlyDictionary<string, SnapshotFile> Files, IReadOnlyList<string> Directories)
{
    internal SourceScan Scan { get; private init; } = new(new FileFilter());

    public static FileInventory Read(string root, CancellationToken cancellationToken = default, FileFilter? filter = null)
    {
        filter ??= new FileFilter();
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"作業元が見つかりません: {root}"));
        var files = new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var scan = new SourceScan(filter);
        foreach (var (entry, relative, excluded) in scan.Walk(root, false, cancellationToken))
        {
            if (excluded) continue;
            if (entry is DirectoryInfo) directories.Add(relative);
            else
            {
                using var input = OpenStable(entry.FullName);
                if (scan.TooLarge(relative, input.Length)) continue;
                var hash = Hash(input);
                if (!files.TryAdd(relative, new SnapshotFile(relative, hash, input.Length)))
                    throw new SafetyException(L.F($"大文字小文字だけが異なる重複ファイルです: {relative}"));
            }
        }
        // "Only these" would otherwise mirror every empty folder.
        if (filter.Mode == FilterMode.Only)
            directories = directories.Where(d => files.Keys.Any(f => f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToList();
        return new FileInventory(files, directories) { Scan = scan };
    }

    public static FileStream OpenStable(string path)
    {
        PathSafety.EnsureNoLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    }

    public static string Hash(Stream stream)
    {
        stream.Position = 0;
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        return hash;
    }

    public static string? HashIfExists(string path)
    {
        PathSafety.EnsureNoLinks(path);
        if (Directory.Exists(path)) throw new SafetyException(L.F($"ファイルの場所にフォルダーがあります: {path}"));
        try { using var input = OpenStable(path); return Hash(input); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static SnapshotFile Capture(string root, string relative, string outputRoot, string? expectedHash = null)
    {
        var source = PathSafety.Resolve(root, relative);
        var target = PathSafety.Resolve(outputRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var input = OpenStable(source);
        var hash = Hash(input);
        if (expectedHash != null && hash != expectedHash)
            throw new SafetyException(L.F($"確認後にファイルが変更されました。再確認してください: {relative}"));
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
        if (Hash(output) != hash) throw new SafetyException(L.F($"退避データの照合に失敗しました: {relative}"));
        return new SnapshotFile(relative, hash, output.Length);
    }
}

internal sealed class SourceScan(FileFilter filter)
{
    private readonly GitIgnore ignore = new();
    private readonly HashSet<string> oversized = new(StringComparer.OrdinalIgnoreCase);

    public bool TooLarge(string relative, long length)
    {
        if (length > filter.MaxFileSizeBytes)
        {
            oversized.Add(relative);
            return true;
        }
        return false;
    }

    // A missing tracked file may also be under a now-ignored, unvisited directory.
    public bool IsExcluded(string relative, long previousLength)
    {
        if (!filter.Includes(relative) || oversized.Contains(relative) || previousLength > filter.MaxFileSizeBytes) return true;
        if (!filter.UseGitIgnore) return false;
        for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            if (ignore.Ignores(parent, true)) return true;
        return ignore.Ignores(relative, false);
    }

    public IEnumerable<(FileSystemInfo Info, string Relative, bool Excluded)> Walk(string root, bool summary, CancellationToken token)
    {
        var pending = new Stack<(string Path, bool Skipped)>();
        pending.Push((root, false));
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            PathSafety.EnsureNoLinks(directory.Path);
            // Never suppress enumeration or rule-file errors. A partial scan cannot establish deletions.
            var entries = new DirectoryInfo(directory.Path).EnumerateFileSystemInfos()
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (filter.UseGitIgnore && !directory.Skipped)
                foreach (var file in entries.OfType<FileInfo>())
                    if (file.Name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase))
                        ignore.Load(root, file, token);

            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry.FullName);
                PathSafety.Resolve(root, relative);
                if (entry is DirectoryInfo)
                {
                    var skipped = directory.Skipped || filter.SkipsFolder(entry.Name) || ignore.Ignores(relative, true);
                    if (summary || !skipped) pending.Push((entry.FullName, skipped));
                    yield return (entry, relative, skipped);
                }
                else
                {
                    var excluded = directory.Skipped || !filter.Includes(relative) || ignore.Ignores(relative, false)
                        || (filter.MaxFileSizeBytes != null && TooLarge(relative, ((FileInfo)entry).Length));
                    yield return (entry, relative, excluded);
                }
            }
        }
    }
}
