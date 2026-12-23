using System.Security.Cryptography;

namespace Palim.Core;

public sealed record FileInventory(IReadOnlyDictionary<string, SnapshotFile> Files, IReadOnlyList<string> Directories)
{
    public IReadOnlyList<PendingFile> PendingFiles { get; init; } = [];
    internal SourceScan Scan { get; private init; } = new(new FileFilter());

    public static FileInventory Read(string root, CancellationToken cancellationToken = default, FileFilter? filter = null) =>
        Read(root, cancellationToken, filter, new PendingSet([]));

    internal static FileInventory Read(string root, CancellationToken cancellationToken, FileFilter? filter, PendingSet held, ScanHashes? hashes = null, bool destination = false)
    {
        filter ??= new FileFilter();
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"作業元が見つかりません: {root}"));
        var files = new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var scan = new SourceScan(filter);
        foreach (var (entry, relative, excluded) in scan.Walk(root, false, cancellationToken))
        {
            if (entry is DirectoryInfo)
            {
                if (excluded && !destination) continue;
                PathSafety.Resolve(root, relative);
                if (!excluded) directories.Add(relative);
                continue;
            }
            if (destination && relative.Equals(PathSafety.MarkerName, StringComparison.OrdinalIgnoreCase)
                || FolderCatalog.IsTakeoverStage(relative))
            {
                PathSafety.EnsureNoLinks(entry.FullName);
                continue;
            }
            if (!excluded && !seen.Add(relative))
                throw new SafetyException(L.F($"大文字小文字だけが異なる重複ファイルです: {relative}"));
            try
            {
                var path = PathSafety.Resolve(root, relative);
                if (destination) PathSafety.EnsureSingleLinkForWrite(path);
                if (excluded) continue;
                using var input = OpenStable(path);
                if (scan.TooLarge(relative, input.Length)) continue;
                files.Add(relative, new SnapshotFile(relative, hashes?.Source(relative, input) ?? Hash(input), input.Length));
            }
            catch (Exception error) when (!excluded && held.Record(relative, error)) { }
            catch (Exception error) { CopyError.At(error, relative, destination ? CopyLocation.Destination : CopyLocation.Source); throw; }
        }
        // "Only these" would otherwise mirror every empty folder.
        if (filter.Mode == FilterMode.Only)
            directories = directories.Where(d => seen.Any(f => f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToList();
        return new FileInventory(files, directories) { PendingFiles = held.Files, Scan = scan };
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

    public static string? HashIfExists(string path) => HashIfExists(path, null);

    internal static string? HashIfExists(string path, FileRecord? record)
    {
        PathSafety.EnsureNoLinks(path);
        if (Directory.Exists(path)) throw new SafetyException(L.F($"ファイルの場所にフォルダーがあります: {path}"));
        try
        {
            using var input = OpenStable(path);
            return record == null ? Hash(input) : ScanHashes.Destination(record, input);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static SnapshotFile Capture(string root, string relative, string outputRoot, string? expectedHash = null) =>
        TryCapture(root, relative, outputRoot, expectedHash, null)!;

    internal static SnapshotFile? TryCapture(string root, string relative, string outputRoot, string? expectedHash, PendingSet? held, string? inputRelative = null)
    {
        string target;
        try { target = PathSafety.Resolve(outputRoot, relative); }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Local); throw; }
        FileStream stream;
        try { stream = OpenStable(PathSafety.Resolve(root, inputRelative ?? relative)); }
        catch (Exception error) when (held != null && held.Record(relative, error)) { return null; }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Source); throw; }
        using var input = stream;
        string hash;
        try { hash = Hash(input); }
        catch (Exception error) when (held != null && held.Record(relative, error)) { return null; }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Source); throw; }
        if (expectedHash != null && hash != expectedHash)
        {
            var message = L.F($"確認後にファイルが変更されました。再確認してください: {relative}");
            if (held == null) throw new SafetyException(message);
            held.Add(relative, message);
            return null;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            input.CopyTo(output);
            output.Flush(true);
            if (Hash(output) != hash) throw new SafetyException(L.F($"退避データの照合に失敗しました: {relative}"));
            return new SnapshotFile(relative, hash, output.Length);
        }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Local); throw; }
    }
}

internal sealed class PendingSet
{
    private readonly Dictionary<string, PendingFile> prior;
    private readonly Dictionary<string, PendingFile> current;

    public PendingSet(IEnumerable<PendingFile> previous, bool keepPrevious = false)
    {
        prior = previous.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        current = keepPrevious ? new(prior, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    }

    public List<PendingFile> Files => current.Values.ToList();
    public bool Contains(string relative) => current.ContainsKey(relative);

    // Only use for individual files. Enumeration, state and recovery errors must escape.
    public bool Record(string relative, Exception error)
    {
        if (error is SafetyException || error is not (IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception))
            return false;
        var cause = CopyError.Code(error) switch
        {
            5 => PendingCause.AccessDenied,
            32 or 33 => PendingCause.InUse,
            _ => PendingCause.Other
        };
        if (cause == PendingCause.Other) return false;
        Add(relative, CopyError.Describe(error, relative), cause);
        return true;
    }

    public void Add(string relative, string reason, PendingCause cause = PendingCause.Other)
    {
        var since = prior.GetValueOrDefault(relative)?.SinceUtc ?? DateTimeOffset.UtcNow;
        current.TryAdd(relative, new PendingFile(relative, reason, since) { Cause = cause });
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
                    {
                        try { ignore.Load(root, file, token); }
                        catch (Exception error) { CopyError.At(error, Path.GetRelativePath(root, file.FullName), CopyLocation.Source); throw; }
                    }

            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo)
                {
                    var skipped = directory.Skipped || filter.SkipsFolder(entry.Name) || ignore.Ignores(relative, true);
                    // Never follow a link while only counting; copying rejects it with a message.
                    if (summary && entry.LinkTarget != null)
                    {
                        if (!skipped) throw new SafetyException(L.F($"リンクは対象にできません: {entry.FullName}"));
                    }
                    else if (summary || !skipped) pending.Push((entry.FullName, skipped));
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
