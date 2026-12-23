using System.Globalization;
using System.Text.RegularExpressions;

namespace Palim.Core;

public sealed partial class FolderCatalog
{
    internal static bool OverlapsRecovery(string folder, BackupProfile other, bool includeRecovery = true)
    {
        string[] paths = [other.SourceDirectory, other.BackupDirectory, other.StateDirectory,
            other.SnapshotLocation ?? SnapshotStore.DirectoryFor(other)];
        bool Overlaps(string path) => PathSafety.Within(folder, path) || PathSafety.Within(path, folder);
        return paths.Any(Overlaps) || includeRecovery && Overlaps(other.RecoveryDirectory);
    }

    private void CheckRecoveryRoots(BackupProfile profile)
    {
        foreach (var other in profiles)
            if (profile.Id != other.Id && (OverlapsRecovery(profile.RecoveryDirectory, other)
                || OverlapsRecovery(other.RecoveryDirectory, profile)))
                throw new SafetyException(L.F($"ほかのバックアップと重なっています: {DisplayName(other)}"));
    }
}

public sealed partial class BackupEngine
{
    private bool IsCopyStage(string folder)
    {
        var match = Regex.Match(Path.GetFileName(folder), @"\Acopy-stage-([0-9]{8}-[0-9]{6})-[a-fA-F0-9]{32}\z");
        return DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _)
            && !FolderCatalog.OverlapsRecovery(folder, profile, includeRecovery: false)
            && !(catalog?.Profiles.Any(p => p.Id != profile.Id && FolderCatalog.OverlapsRecovery(folder, p)) ?? false);
    }

    private void PreserveCollisions(string recovery, Dictionary<string, string?> updates, CancellationToken token)
    {
        var source = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
        foreach (var (relative, file) in source.Files)
        {
            token.ThrowIfCancellationRequested();
            if (state.Files.ContainsKey(relative)) continue;
            var path = PathSafety.Resolve(profile.BackupDirectory, relative);
            if (TypeConflict(path)) continue;
            var actual = FileInventory.HashIfExists(path);
            if (actual == null || actual == file.Hash) continue;
            FileInventory.Capture(profile.BackupDirectory, relative, recovery, actual);
            updates.Add(relative, actual);
        }
    }

    private void RecordScan(string relative, HistoryKind kind, string? hash, long length,
        string? preserved = null, string? preservedHash = null, bool commit = false)
    {
        var entry = NewEntry(relative, kind, hash, length, preserved, preservedHash);
        state.PendingHistory.Add(entry);
        if (commit) Save(); // Commit the destination and its journal obligation together.
        TryAppend(entry);
    }

    private void RetryHistory(CancellationToken token)
    {
        if (state.PendingHistory.Count == 0) return;
        try
        {
            // A crash after flush but before saving state must not duplicate a row.
            var written = ReadJournal(token).OfType<HistoryEntry>().ToHashSet();
            state.PendingHistory.RemoveAll(written.Contains);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        foreach (var entry in state.PendingHistory.ToArray())
        {
            token.ThrowIfCancellationRequested();
            TryAppend(entry);
        }
        Save();
    }

    private void TryAppend(HistoryEntry entry)
    {
        try
        {
            AppendHistory(entry);
            state.PendingHistory.Remove(entry);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogError(error);
            Log(L.F($"履歴を記録できませんでした: {entry.RelativePath} ({CopyError.Describe(error, entry.RelativePath, CopyLocation.Local)})"));
        }
    }
}
