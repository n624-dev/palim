using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Palim.Core;

public enum HistoryKind { Added, Updated, DeletedAtSource, Restored, Reconciled }

// Hash and Length describe the resulting version (the retained copy for a deletion).
// Imported rows describe the preserved file itself, since the outcome is unknown.
public sealed record HistoryEntry(DateTimeOffset TimeUtc, string RelativePath, HistoryKind Kind,
    string? Hash, long Length, string? PreservedPath, string? PreservedHash)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PreservesPreviousVersion => PreservedPath != null && Kind is HistoryKind.Updated or HistoryKind.Restored;
}

public sealed partial class BackupEngine
{
    private static readonly JsonSerializerOptions JournalOptions = new(JsonFiles.Options) { WriteIndented = false };
    private string JournalPath => Path.Combine(profile.StateDirectory, "history.jsonl");

    public async Task<IReadOnlyList<HistoryEntry>> ReadHistoryAsync(string? relativePath = null, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            PathSafety.EnsureSingleLinkForWrite(JournalPath);
            TrySettleWrites();
            var history = (File.Exists(JournalPath) ? ReadJournal(token).OfType<HistoryEntry>() : ImportHistory(token)).ToList();
            // An interrupted copy may not have reached the journal yet.
            var known = history.ToHashSet();
            var preserved = history.Select(e => e.PreservedPath).ToHashSet();
            history.AddRange(state.PendingHistory.Concat(state.UnsettledWrites.Where(w => w.PreservedPath != null).Select(OutcomeUnknown))
                .Where(e => !known.Contains(e) && (e.PreservedPath == null || !preserved.Contains(e.PreservedPath))));
            var entries = history
                .Where(e => relativePath == null || SamePath(e.RelativePath, relativePath)).ToList();
            entries.Reverse();
            return entries.OrderByDescending(e => e.TimeUtc).ToArray();
        }
        finally { gate.Release(); }
    }

    private List<HistoryEntry>? incompleteImports;

    private static bool IsIncompleteImport(HistoryEntry entry) =>
        entry is { PreservedPath: not null, Hash: null, PreservedHash: null, Length: 0 };

    private IEnumerable<HistoryEntry?> ReadJournal(CancellationToken token)
    {
        // A later successful import supersedes its placeholder, including after a crash.
        var gaps = new Dictionary<string, HistoryEntry>();
        foreach (var line in File.ReadLines(JournalPath))
        {
            token.ThrowIfCancellationRequested();
            HistoryEntry? entry = null;
            try { entry = JsonSerializer.Deserialize<HistoryEntry>(line, JournalOptions); }
            catch (JsonException) { } // A crash fragment may remain between good lines after restart.
            if (entry == null || string.IsNullOrWhiteSpace(entry.RelativePath) || !Enum.IsDefined(entry.Kind))
            {
                yield return null;
                continue;
            }
            if (IsIncompleteImport(entry))
            {
                gaps[entry.PreservedPath!] = entry;
                continue;
            }
            if (entry.PreservedPath != null && entry.PreservedHash != null) gaps.Remove(entry.PreservedPath);
            yield return entry;
        }
        foreach (var gap in gaps.Values) yield return gap;
    }

    private void RetryImports(CancellationToken token)
    {
        if (state.HasIncompleteImports == false) return;
        try
        {
            incompleteImports ??= ReadJournal(token).OfType<HistoryEntry>().Where(IsIncompleteImport).ToList();
        }
        catch (Exception error) when (IsReadError(error)) { return; }

        for (var i = incompleteImports.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var gap = incompleteImports[i];
            try
            {
                var path = ResolvePreservedPath(gap);
                if (path == null) continue;
                PathSafety.EnsureSingleLinkForWrite(path);
                using var file = FileInventory.OpenStable(path);
                var hash = FileInventory.Hash(file);
                AppendHistory([gap with { Hash = hash, PreservedHash = hash, Length = file.Length }]);
                incompleteImports.RemoveAt(i);
            }
            catch (Exception error) when (IsReadError(error)) { }
        }
        state.HasIncompleteImports = incompleteImports.Count != 0;
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(left.Replace('\\', '/'), right.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    public string? GetPreservedPath(HistoryEntry entry)
    {
        if (string.IsNullOrEmpty(entry.PreservedHash)) return null;
        var path = ResolvePreservedPath(entry);
        if (path == null) return null;
        PathSafety.EnsureSingleLinkForWrite(path);
        return File.Exists(path) ? path : null;
    }

    private string? ResolvePreservedPath(HistoryEntry entry)
    {
        if (entry.PreservedPath == null) return null;
        var parts = entry.PreservedPath.Split(['/', '\\'], 2);
        if (parts.Length != 2 || !TryFolder(parts[0], out var kind, out _) || kind != entry.Kind
            || !SamePath(parts[1], entry.RelativePath)) return null;
        var root = PathSafety.Resolve(profile.RecoveryDirectory, parts[0]);
        return PathSafety.Resolve(root, entry.RelativePath);
    }

    public async Task<RestorePlan> PrepareHistoryRestoreAsync(HistoryEntry entry, CancellationToken token = default)
    {
        if (GetPreservedPath(entry) == null)
            throw new SafetyException(L.T("退避した履歴ファイルが見つかりません。"));
        var folder = entry.PreservedPath!.Split(['/', '\\'], 2)[0];
        return await PrepareAsync([entry.RelativePath], PathSafety.Resolve(profile.RecoveryDirectory, folder),
            entry.PreservedHash, token);
    }

    private void Record(string relative, HistoryKind kind, string? hash, long length,
        string? preserved = null, string? preservedHash = null)
    {
        var entry = NewEntry(relative, kind, hash, length, preserved, preservedHash);
        try { AppendHistory([entry]); }
        catch
        {
            state.PendingHistory.Add(entry);
            throw;
        }
    }

    private HistoryEntry NewEntry(string relative, HistoryKind kind, string? hash, long length,
        string? preserved, string? preservedHash) =>
        new(DateTimeOffset.UtcNow, relative, kind, hash, length,
            preserved == null ? null : Path.GetRelativePath(profile.RecoveryDirectory, preserved), preservedHash);

    private void AppendHistory(IEnumerable<HistoryEntry> entries)
    {
        PathSafety.EnsureSingleLinkForWrite(JournalPath);
        using var stream = new FileStream(JournalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        foreach (var entry in entries) WriteEntry(stream, entry);
        stream.Flush(true);
    }

    private static void WriteEntry(Stream stream, HistoryEntry entry)
    {
        JsonSerializer.Serialize(stream, entry, JournalOptions);
        stream.WriteByte((byte)'\n');
    }

    // Publish the import atomically before preserving new versions.
    private void EnsureJournal(CancellationToken token)
    {
        PathSafety.EnsureSingleLinkForWrite(JournalPath);
        if (File.Exists(JournalPath)) return;
        var temporary = JournalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                incompleteImports = [];
                foreach (var entry in ImportHistory(token))
                {
                    if (IsIncompleteImport(entry)) incompleteImports.Add(entry);
                    WriteEntry(stream, entry);
                }
                stream.Flush(true);
            }
            File.Move(temporary, JournalPath);
            state.HasIncompleteImports = incompleteImports.Count != 0;
        }
        finally { File.Delete(temporary); }
    }

    private IEnumerable<HistoryEntry> ImportHistory(CancellationToken token)
    {
        PathSafety.EnsureNoLinks(profile.RecoveryDirectory);
        if (!Directory.Exists(profile.RecoveryDirectory)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(profile.RecoveryDirectory))
        {
            token.ThrowIfCancellationRequested();
            if (!TryFolder(Path.GetFileName(folder), out var kind, out var time)) continue;
            foreach (var file in PreservedFiles(folder))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(folder, file);
                string? hash;
                long length;
                try
                {
                    PathSafety.EnsureSingleLinkForWrite(file);
                    using var input = FileInventory.OpenStable(PathSafety.Resolve(folder, relative));
                    hash = FileInventory.Hash(input);
                    length = input.Length;
                }
                catch (SafetyException) { continue; }
                catch (Exception error) when (IsReadError(error))
                {
                    // Keep the gap visible to integrity checks without authorizing a restore.
                    hash = null;
                    length = 0;
                }
                yield return new HistoryEntry(time, relative, kind, hash, length,
                    Path.GetRelativePath(profile.RecoveryDirectory, file), hash);
            }
        }
    }

    private static bool TryFolder(string name, out HistoryKind kind, out DateTimeOffset time)
    {
        var valid = TryRecoveryFolder(name, out var purpose, out time);
        kind = purpose switch
        {
            "initial-source" => HistoryKind.Added,
            "backup-before-update" => HistoryKind.Updated,
            "destination-before-reconcile" => HistoryKind.Reconciled,
            _ => HistoryKind.Restored
        };
        return valid && !purpose.StartsWith("restore-stage-", StringComparison.Ordinal);
    }

    private static bool TryRecoveryFolder(string name, out string purpose, out DateTimeOffset time)
    {
        var match = Regex.Match(name, @"\A(initial-source|backup-before-update|(?:source-before-restore|restore-stage)-[a-fA-F0-9]{32}"
            + @"|source-write-rollback|destination-before-reconcile)-(\d{8}-\d{6})-[a-fA-F0-9]{32}\z");
        purpose = match.Groups[1].Value;
        return DateTimeOffset.TryParseExact(match.Groups[2].Value, "yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }

    private static IEnumerable<string> PreservedFiles(string folder)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) yield break;
        PathSafety.EnsureNoLinks(folder);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
            if (!Path.GetRelativePath(folder, path).StartsWith(".msys-backup-", StringComparison.OrdinalIgnoreCase))
                yield return path;
    }

    // Only our current stage, with another verified copy at source (held)
    // or destination (committed). Never recurse or sweep earlier attempts.
    private void RemoveCopyStage(string stage, string relative, string? hash, string otherRoot)
    {
        try
        {
            if (!IsCopyStage(stage)) return;
            if (hash == null) { Directory.Delete(stage); return; }
            var path = PathSafety.Resolve(stage, relative);
            PathSafety.EnsureSingleLinkForWrite(path);
            using var other = FileInventory.OpenStable(PathSafety.Resolve(otherRoot, relative));
            if (FileInventory.HashIfExists(path) != hash || FileInventory.Hash(other) != hash) return;
            File.Delete(path);
            var root = PathSafety.Normalize(stage);
            for (var dir = Path.GetDirectoryName(path); dir != null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
                Directory.Delete(dir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private static void RemoveStage(string folder)
    {
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
            PathSafety.EnsureNoLinks(folder);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) RemoveStage(path);
                else
                {
                    PathSafety.EnsureSingleLinkForWrite(path);
                    File.Delete(path);
                }
            }
            Directory.Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
