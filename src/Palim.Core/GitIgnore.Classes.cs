namespace Palim.Core;

internal sealed partial class GitIgnore
{
    // Retry only the most recent star. Each other token consumes one character.
    private static bool MatchesClasses(string pattern, string name)
    {
        int p = 0, i = 0, star = -1, retry = 0;
        while (i < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = ++p;
                retry = i;
            }
            else if (p < pattern.Length && MatchesCharacter(pattern, ref p, char.ToUpperInvariant(name[i]))) i++;
            else if (star >= 0) { p = star; i = ++retry; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static bool MatchesCharacter(string pattern, ref int p, char value)
    {
        var ch = pattern[p++];
        if (ch == '?') return true;
        if (ch != '[') return char.ToUpperInvariant(ch) == value;

        var start = p;
        var negate = start < pattern.Length && pattern[start] is '!' or '^';
        if (negate) start++;
        // A leading ] belongs to the class. An unmatched [ is literal.
        if (start == pattern.Length) return value == '[';
        var end = pattern.IndexOf(']', start + 1);
        if (end < 0) return value == '[';
        p = end + 1;
        for (var j = start; j < end; j++)
        {
            var first = char.ToUpperInvariant(pattern[j]);
            var last = first;
            if (j + 2 < end && pattern[j + 1] == '-')
            {
                j += 2;
                last = char.ToUpperInvariant(pattern[j]);
            }
            if (first <= value && value <= last) return !negate;
        }
        return negate;
    }
}
