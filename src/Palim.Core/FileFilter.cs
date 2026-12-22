namespace Palim.Core;

public enum FilterMode { All, Exclude, Only }

/// <summary>Which source files are copied. A file that is filtered out is never treated as deleted.</summary>
public sealed record FileFilter
{
    public FilterMode Mode { get; init; } = FilterMode.All;
    public IReadOnlyList<string> Extensions { get; init; } = [];
    /// <summary>Folder names skipped at any depth, in every mode.</summary>
    public IReadOnlyList<string> ExcludedFolders { get; init; } = [];

    public static readonly IReadOnlyList<string> DefaultExcludedFolders = [".gnupg", ".ssh"];

    public static string NormalizeExtension(string text)
    {
        var value = text.Trim().TrimStart('*');
        return value.Length == 0 ? "" : value.StartsWith('.') ? value : "." + value;
    }

    public bool SkipsFolder(string name) => ExcludedFolders.Contains(name, StringComparer.OrdinalIgnoreCase);

    public bool Includes(string relativePath)
    {
        var parts = relativePath.Split('/', '\\');
        if (parts[..^1].Any(SkipsFolder)) return false;
        if (Mode == FilterMode.All) return true;
        var listed = Extensions.Contains(Path.GetExtension(parts[^1]), StringComparer.OrdinalIgnoreCase);
        return Mode == FilterMode.Only ? listed : !listed;
    }
}

public sealed record SourceSummary(IReadOnlyList<string> Included, IReadOnlyList<string> Excluded, long IncludedBytes)
{
    public IReadOnlyList<PendingFile> PendingFiles { get; init; } = [];

    /// <summary>Counts what would be copied, without reading file contents.</summary>
    public static SourceSummary Read(string root, FileFilter filter, CancellationToken token = default)
    {
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"フォルダーが見つかりません: {root}"));
        var included = new List<string>();
        var excluded = new List<string>();
        var held = new PendingSet([]);
        long bytes = 0;
        var pending = new Stack<(string Path, bool Skipped)>();
        pending.Push((root, false));
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in new DirectoryInfo(directory.Path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo folder)
                {
                    var skipped = directory.Skipped || filter.SkipsFolder(folder.Name);
                    // Never follow a link while only counting; copying rejects it with a message.
                    if (folder.LinkTarget == null) pending.Push((folder.FullName, skipped));
                    else if (!skipped) throw new SafetyException(L.F($"リンクは対象にできません: {folder.FullName}"));
                }
                else if (!directory.Skipped && filter.Includes(relative))
                {
                    try
                    {
                        using var input = FileInventory.OpenStable(entry.FullName);
                        bytes += input.Length;
                        included.Add(relative);
                    }
                    catch (Exception error) when (held.Record(relative, error)) { }
                }
                else excluded.Add(relative);
            }
        }
        included.Sort(StringComparer.OrdinalIgnoreCase);
        excluded.Sort(StringComparer.OrdinalIgnoreCase);
        return new SourceSummary(included, excluded, bytes) { PendingFiles = held.Files };
    }
}
