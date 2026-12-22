using System.Security.Cryptography;
using System.Text;

namespace Palim.Core;

public enum DiffFileKind { Text, Binary, TooLarge }
public enum DiffLineKind { Unchanged, Removed, Added }

public sealed record DiffFile(long Length, string Hash, DateTime LastWriteTimeUtc, DiffFileKind Kind, bool? EndsWithNewline);
public sealed record DiffLine(DiffLineKind Kind, int? PastNumber, int? CurrentNumber, string Text);
public sealed record FileDiff(DiffFile Past, DiffFile Current, IReadOnlyList<DiffLine> Lines)
{
    public static Task<FileDiff> CompareAsync(string pastPath, string currentPath, CancellationToken token = default) =>
        Task.Run(() =>
        {
            var past = Read(pastPath, token, out var before);
            var current = Read(currentPath, token, out var after);
            return new FileDiff(past, current, before == null || after == null ? [] : Compare(before, after, token));
        }, token);

    internal static FileStream Open(string path)
    {
        path = PathSafety.Normalize(path);
        PathSafety.EnsureSingleLinkForWrite(path);
        return FileInventory.OpenStable(path);
    }

    private static DiffFile Read(string path, CancellationToken token, out List<string>? lines)
    {
        token.ThrowIfCancellationRequested();
        using var input = Open(path);
        var time = File.GetLastWriteTimeUtc(input.SafeFileHandle);
        lines = null;
        if (input.Length > 2 * 1024 * 1024)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
            }
            return new(input.Length, Convert.ToHexStringLower(hash.GetHashAndReset()), time, DiffFileKind.TooLarge, null);
        }

        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var text = Decode(bytes);
        if (text == null || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return new(bytes.Length, digest, time, DiffFileKind.Binary, null);

        using var reader = new StringReader(text);
        var result = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (result.Count == 20000) return new(bytes.Length, digest, time, DiffFileKind.TooLarge, null);
            result.Add(line);
        }
        lines = result;
        return new(bytes.Length, digest, time, DiffFileKind.Text, text.EndsWith('\n') || text.EndsWith('\r'));
    }

    internal static string? Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (bytes.StartsWith(Encoding.Unicode.Preamble)) return new UnicodeEncoding(false, true, true).GetString(bytes[2..]);
            if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return new UnicodeEncoding(true, true, true).GetString(bytes[2..]);
            var utf8 = new UTF8Encoding(true, true);
            if (bytes.StartsWith(utf8.Preamble)) return utf8.GetString(bytes[3..]);
            try { return utf8.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                return CodePagesEncodingProvider.Instance.GetEncoding(932, EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback)?.GetString(bytes);
            }
        }
        catch (DecoderFallbackException) { return null; }
    }

    // Hirschberg's LCS splits the edit script using two rows of scores. Intern lines
    // locally so repeated comparisons of long, similar strings cost constant time.
    private static List<DiffLine> Compare(List<string> past, List<string> current, CancellationToken token)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Id(string line)
        {
            if (!ids.TryGetValue(line, out var id)) ids.Add(line, id = ids.Count);
            return id;
        }
        var a = past.Select(Id).ToArray();
        var b = current.Select(Id).ToArray();
        var left = new int[b.Length + 1];
        var right = new int[b.Length + 1];
        var result = new List<DiffLine>();
        Append(0, a.Length, 0, b.Length);
        return result;

        void Append(int i, int end, int j, int limit)
        {
            token.ThrowIfCancellationRequested();
            while (i < end && j < limit && a[i] == b[j])
            {
                result.Add(new(DiffLineKind.Unchanged, i + 1, j + 1, past[i]));
                i++;
                j++;
            }
            var tail = end;
            while (i < end && j < limit && a[end - 1] == b[limit - 1])
            {
                end--;
                limit--;
            }

            if (i == end || j == limit || end == i + 1)
            {
                var match = i < end ? Array.IndexOf(b, a[i], j, limit - j) : -1;
                if (match < 0)
                    for (var k = i; k < end; k++) result.Add(new(DiffLineKind.Removed, k + 1, null, past[k]));
                for (; j < limit; j++)
                    result.Add(j == match ? new(DiffLineKind.Unchanged, i + 1, j + 1, past[i])
                        : new(DiffLineKind.Added, null, j + 1, current[j]));
            }
            else
            {
                var mid = (i + end) / 2;
                var width = limit - j;
                Score(left, i, mid, j, width, 1);
                Score(right, end - 1, mid - 1, limit - 1, width, -1);
                var split = 0;
                for (var k = 1; k <= width; k++)
                    if (left[k] + right[width - k] > left[split] + right[width - split]) split = k;
                Append(i, mid, j, j + split);
                Append(mid, end, j + split, limit);
            }
            for (; end < tail; end++, limit++)
                result.Add(new(DiffLineKind.Unchanged, end + 1, limit + 1, past[end]));
        }

        void Score(int[] row, int start, int stop, int first, int width, int step)
        {
            Array.Clear(row, 0, width + 1);
            for (var i = start; i != stop; i += step)
            {
                token.ThrowIfCancellationRequested();
                var diagonal = 0;
                var j = first;
                for (var k = 1; k <= width; k++, j += step)
                {
                    var above = row[k];
                    row[k] = a[i] == b[j] ? diagonal + 1 : Math.Max(above, row[k - 1]);
                    diagonal = above;
                }
            }
        }
    }
}
