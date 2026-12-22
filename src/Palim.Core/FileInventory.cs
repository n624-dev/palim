using System.Security.Cryptography;

namespace Palim.Core;

public sealed record FileInventory(IReadOnlyDictionary<string, SnapshotFile> Files, IReadOnlyList<string> Directories)
{
    public static FileInventory Read(string root, CancellationToken cancellationToken = default, FileFilter? filter = null)
    {
        filter ??= new FileFilter();
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"作業元が見つかりません: {root}"));
        var files = new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PathSafety.EnsureNoLinks(directory);
            // Do not ignore access errors. An incomplete scan must never be interpreted as deletion.
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry);
                PathSafety.Resolve(root, relative);
                if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                {
                    if (filter.SkipsFolder(Path.GetFileName(entry))) continue;
                    directories.Add(relative);
                    pending.Push(entry);
                }
                else if (filter.Includes(relative))
                {
                    using var input = OpenStable(entry);
                    var hash = Hash(input);
                    if (!files.TryAdd(relative, new SnapshotFile(relative, hash, input.Length)))
                        throw new SafetyException(L.F($"大文字小文字だけが異なる重複ファイルです: {relative}"));
                }
            }
        }
        // "Only these" would otherwise mirror every empty folder.
        if (filter.Mode == FilterMode.Only)
            directories = directories.Where(d => files.Keys.Any(f => f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToList();
        return new FileInventory(files, directories);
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
