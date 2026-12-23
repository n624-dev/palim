namespace Palim.Core;

public enum FilterMode { All, Exclude, Only }

public sealed record FilterPreset(string Id, string Name);

/// <summary>Which source files are copied. A file that is filtered out is never treated as deleted.</summary>
public sealed record FileFilter
{
    public FilterMode Mode { get; init; } = FilterMode.All;
    public IReadOnlyList<string> Extensions { get; init; } = [];
    /// <summary>Folder names skipped at any depth, in every mode.</summary>
    public IReadOnlyList<string> ExcludedFolders { get; init; } = [];

    public IReadOnlyList<string> EnabledPresets { get; init; } = [];
    public long? MaxFileSizeBytes { get; init; }
    public bool UseGitIgnore { get; init; }

    public static readonly IReadOnlyList<FilterPreset> Presets =
    [
        new("node_modules", L.T("Node.js の依存関係 (node_modules)")),
        new("build", L.T("ビルド出力 (bin, obj, build, dist)")),
        new("temporary", L.T("一時ファイルとロックファイル (~$*, *.tmp)"))
    ];

    public static readonly IReadOnlyList<string> DefaultExcludedFolders = [".gnupg", ".ssh"];

    public static string NormalizeExtension(string text)
    {
        var value = text.Trim().TrimStart('*');
        return value.Length == 0 ? "" : value.StartsWith('.') ? value : "." + value;
    }

    public bool SkipsFolder(string name) => ExcludedFolders.Contains(name, StringComparer.OrdinalIgnoreCase)
        || (EnabledPresets.Contains("node_modules") && name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
        || (EnabledPresets.Contains("build") && name.ToLowerInvariant() is "bin" or "obj" or "build" or "dist");

    /// <summary>Path rules only. Size and .gitignore require a source scan.</summary>
    public bool Includes(string relativePath)
    {
        var parts = relativePath.Split('/', '\\');
        if (parts[..^1].Any(SkipsFolder)) return false;
        if (EnabledPresets.Contains("temporary") && (parts[^1].StartsWith("~$", StringComparison.Ordinal)
            || parts[^1].EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))) return false;
        if (Mode == FilterMode.All) return true;
        var listed = Extensions.Contains(Path.GetExtension(parts[^1]), StringComparer.OrdinalIgnoreCase);
        return Mode == FilterMode.Only ? listed : !listed;
    }
}

public sealed record SourceSummary(IReadOnlyList<string> Included, IReadOnlyList<string> Excluded, long IncludedBytes)
{
    public IReadOnlyList<PendingFile> PendingFiles { get; init; } = [];

    /// <summary>Counts what would be copied, reading only enabled .gitignore files.</summary>
    public static SourceSummary Read(string root, FileFilter filter, CancellationToken token = default)
    {
        root = PathSafety.Normalize(root);
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) throw new SafetyException(L.F($"フォルダーが見つかりません: {root}"));
        var included = new List<string>();
        var excluded = new List<string>();
        var held = new PendingSet([]);
        long bytes = 0;
        var scan = new SourceScan(filter);
        foreach (var entry in scan.Walk(root, true, token))
        {
            if (entry.Info is not FileInfo file) continue;
            if (entry.Excluded) excluded.Add(entry.Relative);
            else
            {
                try
                {
                    using var input = FileInventory.OpenStable(file.FullName);
                    bytes += input.Length;
                    included.Add(entry.Relative);
                }
                catch (Exception error) when (held.Record(entry.Relative, error)) { }
            }
        }
        included.Sort(StringComparer.OrdinalIgnoreCase);
        excluded.Sort(StringComparer.OrdinalIgnoreCase);
        return new SourceSummary(included, excluded, bytes) { PendingFiles = held.Files };
    }
}
