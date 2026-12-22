using System.Security.Cryptography;

namespace Palim.Core;

public sealed record FileInventory(IReadOnlyDictionary<string, SnapshotFile> Files, IReadOnlyList<string> Directories)
{
    public IReadOnlyList<PendingFile> PendingFiles { get; init; } = [];

    public static FileInventory Read(string root, CancellationToken cancellationToken = default, FileFilter? filter = null) =>
        Read(root, cancellationToken, filter, new PendingSet([]));

    internal static FileInventory Read(string root, CancellationToken cancellationToken, FileFilter? filter, PendingSet held)
    {
        filter ??= new FileFilter();
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"作業元が見つかりません: {root}"));
        var files = new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PathSafety.EnsureNoLinks(directory);
            // Do not ignore access errors. An incomplete scan must never be interpreted as deletion.
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo)
                {
                    PathSafety.Resolve(root, relative);
                    if (filter.SkipsFolder(entry.Name)) continue;
                    directories.Add(relative);
                    pending.Push(entry.FullName);
                }
                else
                {
                    var included = filter.Includes(relative);
                    if (included && !seen.Add(relative))
                        throw new SafetyException(L.F($"大文字小文字だけが異なる重複ファイルです: {relative}"));
                    try
                    {
                        var path = PathSafety.Resolve(root, relative);
                        if (!included) continue;
                        using var input = OpenStable(path);
                        files.Add(relative, new SnapshotFile(relative, Hash(input), input.Length));
                    }
                    catch (Exception error) when (included && held.Record(relative, error)) { }
                }
            }
        }
        // "Only these" would otherwise mirror every empty folder.
        if (filter.Mode == FilterMode.Only)
            directories = directories.Where(d => seen.Any(f => f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToList();
        return new FileInventory(files, directories) { PendingFiles = held.Files };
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

    public static SnapshotFile Capture(string root, string relative, string outputRoot, string? expectedHash = null) =>
        TryCapture(root, relative, outputRoot, expectedHash, null)!;

    internal static SnapshotFile? TryCapture(string root, string relative, string outputRoot, string? expectedHash, PendingSet? held)
    {
        var target = PathSafety.Resolve(outputRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        FileStream stream;
        try { stream = OpenStable(PathSafety.Resolve(root, relative)); }
        catch (Exception error) when (held != null && held.Record(relative, error)) { return null; }
        using var input = stream;
        string hash;
        try { hash = Hash(input); }
        catch (Exception error) when (held != null && held.Record(relative, error)) { return null; }
        if (expectedHash != null && hash != expectedHash)
            throw new SafetyException(L.F($"確認後にファイルが変更されました。再確認してください: {relative}"));
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
        if (Hash(output) != hash) throw new SafetyException(L.F($"退避データの照合に失敗しました: {relative}"));
        return new SnapshotFile(relative, hash, output.Length);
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
        var code = error switch
        {
            UnauthorizedAccessException => 5,
            System.ComponentModel.Win32Exception native => native.NativeErrorCode,
            IOException io when error is not SafetyException && io.HResult < 0 => io.HResult,
            IOException { HResult: 11 } when !OperatingSystem.IsWindows() => 32,
            _ => 0
        };
        var reason = code switch
        {
            5 or unchecked((int)0x80070005) => L.T("アクセスが拒否されました。"),
            32 or 33 or unchecked((int)0x80070020) or unchecked((int)0x80070021) => L.T("ファイルが使用中です。"),
            _ => null
        };
        if (reason == null) return false;
        var since = prior.GetValueOrDefault(relative)?.SinceUtc ?? DateTimeOffset.UtcNow;
        current.TryAdd(relative, new PendingFile(relative, reason, since));
        return true;
    }
}
