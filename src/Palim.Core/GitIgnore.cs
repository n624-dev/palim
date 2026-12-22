using System.IO.Enumeration;

namespace Palim.Core;

// Rules are relative to the directory containing each .gitignore, in file order.
internal sealed partial class GitIgnore
{
    private sealed record Rule(string[] Parts, bool Anchored, bool DirectoryOnly, bool Negated);
    private readonly Dictionary<string, List<Rule>> rules = new(StringComparer.OrdinalIgnoreCase);

    public void Load(string root, FileInfo file, CancellationToken token)
    {
        using var input = FileInventory.OpenStable(file.FullName);
        using var reader = new StreamReader(input);
        var folder = Path.GetRelativePath(root, file.DirectoryName!);
        var local = new List<Rule>();
        rules.Add(folder == "." ? "" : folder.Replace('\\', '/'), local);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            var pattern = line.TrimEnd(' ');
            if (pattern.StartsWith('#')) continue;
            var negated = pattern.StartsWith('!');
            if (negated) pattern = pattern[1..];
            if (pattern.StartsWith(@"\#") || pattern.StartsWith(@"\!")) pattern = pattern[1..];
            var directory = pattern.EndsWith('/');
            if (directory) pattern = pattern[..^1];
            if (pattern.Length == 0) continue;
            local.Add(new Rule(pattern.TrimStart('/').Split('/'), pattern.Contains('/'), directory, negated));
        }
    }

    public bool Ignores(string relative, bool directory)
    {
        if (rules.Count == 0) return false;
        var path = relative.Replace('\\', '/');
        var ignored = false;
        var start = 0;
        while (true)
        {
            var parent = start == 0 ? "" : path[..(start - 1)];
            if (rules.TryGetValue(parent, out var local))
            {
                var parts = path[start..].Split('/');
                foreach (var rule in local)
                {
                    if (rule.DirectoryOnly && !directory) continue;
                    if (rule.Anchored ? Matches(rule.Parts, parts) : MatchesName(rule.Parts[0], parts[^1]))
                        ignored = !rule.Negated;
                }
            }
            start = path.IndexOf('/', start) + 1;
            if (start == 0) return ignored;
        }
    }

    private static bool MatchesName(string pattern, string name) =>
        pattern.Contains('[') ? MatchesClasses(pattern, name) : FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);

    // A whole ** component consumes zero or more directories. A trailing /** needs a child.
    private static bool Matches(string[] pattern, string[] path)
    {
        int p = 0, i = 0, star = -1, retry = 0;
        while (i < path.Length)
        {
            if (p < pattern.Length && pattern[p] == "**")
            {
                if (p == pattern.Length - 1) return true;
                star = ++p;
                retry = i;
            }
            else if (p < pattern.Length && MatchesName(pattern[p], path[i])) { p++; i++; }
            else if (star >= 0) { p = star; i = ++retry; }
            else return false;
        }
        return p == pattern.Length;
    }
}
