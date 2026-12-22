namespace Palim.Core;

/// <summary>Shortens a path for display by leaving out its middle, so the folder's own name stays visible.</summary>
public static class PathText
{
    public static string ShortenMiddle(string path, Func<string, bool> fits)
    {
        if (fits(path)) return path;
        var separator = path.Contains('\\') ? '\\' : '/';
        var parts = path.TrimEnd(separator).Split(separator);
        // A network path starts with two separators; its server and share stay together.
        var head = path.StartsWith(@"\\", StringComparison.Ordinal) ? Math.Min(4, parts.Length) : parts[0].Length == 0 ? 2 : 1;
        if (parts.Length <= head) return path;
        var start = string.Join(separator, parts[..head]);
        for (var first = head + 1; first < parts.Length; first++)
        {
            var candidate = start + separator + "…" + separator + string.Join(separator, parts[first..]);
            if (fits(candidate)) return candidate;
        }
        // Not even the start and the name fit: the name matters more.
        return "…" + separator + parts[^1];
    }
}
