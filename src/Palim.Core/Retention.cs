namespace Palim.Core;

/// <summary>Each null limit is unrestricted. MaxBytes applies separately to each folder.</summary>
public sealed record RetentionSettings(int? Days = null, long? MaxBytes = null)
{
    internal void Validate()
    {
        if (Days is not (null or 30 or 60 or 90) || MaxBytes < 0)
            throw new SafetyException(L.T("退避データの保持期間または容量の上限が不正です。"));
    }
}

/// <summary>DeleteCount counts recovery folders, including all their files.</summary>
public sealed record RetentionPreview(long CurrentBytes, int DeleteCount, long DeleteBytes);

public sealed partial class BackupEngine
{
    private readonly FolderCatalog? catalog;
    private RetentionSettings? lastRetention;
    private DateTimeOffset nextRetentionUtc;

    public async Task<RetentionPreview> PreviewRetentionAsync(RetentionSettings settings, CancellationToken token = default)
    {
        settings.Validate();
        await gate.WaitAsync(token);
        try { return PlanRetention(settings, DateTimeOffset.UtcNow, [], token); }
        finally { gate.Release(); }
    }

    internal async Task CheckStartupRetentionAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => CheckRetention(default)).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    // Called under the engine gate. A restore may still need any
    // version in recovery, including its input, staged files and rollback copies.
    private void CheckRetention(CancellationToken token)
    {
        if (catalog == null || state.PendingHistory.Count != 0 || state.UnsettledWrites.Count != 0 || state.Mode == BackupMode.Restoring) return;
        var settings = catalog.Retention;
        var now = DateTimeOffset.UtcNow;
        if (lastRetention == settings && now < nextRetentionUtc) return;
        lastRetention = settings;
        nextRetentionUtc = now.AddDays(1);
        if (settings.Days == null && settings.MaxBytes == null) return;
        try
        {
            var profiles = catalog.Profiles;
            var remove = new List<string>();
            PlanRetention(settings, now, remove, token);
            var previous = state.PurgedRecoveryFolders.Count;
            try
            {
                foreach (var path in remove)
                {
                    token.ThrowIfCancellationRequested();
                    if (catalog.Retention != settings || catalog.Profiles != profiles) break;
                    PurgeRecovery(path);
                    state.PurgedRecoveryFolders.Add(Path.GetFileName(path));
                }
            }
            finally
            {
                if (state.PurgedRecoveryFolders.Count != previous) Save();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // An incomplete inventory cannot justify evicting anything. Retry next day.
        }
    }

    // Require a successful top-level delete. Best-effort stage cleanup alone cannot
    // distinguish a completed purge from a missing or inaccessible directory.
    private static void PurgeRecovery(string folder)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new SafetyException(L.F($"リンクは対象にできません: {folder}"));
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

    private RetentionPreview PlanRetention(RetentionSettings settings, DateTimeOffset now, List<string> remove,
        CancellationToken token)
    {
        var root = profile.RecoveryDirectory;
        if (catalog != null)
        {
            foreach (var other in catalog.Profiles)
            {
                if (other.Id == profile.Id) continue;
                string[] paths = [other.SourceDirectory, other.BackupDirectory, other.StateDirectory, other.RecoveryDirectory, SnapshotStore.DirectoryFor(other)];
                if (paths.Any(path => PathSafety.Within(root, path) || PathSafety.Within(path, root)))
                    throw new SafetyException(L.F($"ほかのバックアップと重なっています: {other.SourceDirectory}"));
            }
        }
        PathSafety.EnsureNoLinks(root);
        if (!Directory.Exists(root)) return new(0, 0, 0);
        var folders = new List<(string Path, DateTimeOffset Time, long Bytes)>();
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            if (!TryRecoveryFolder(Path.GetFileName(path), out _, out var time)) continue;
            if (RecoveryBytes(new DirectoryInfo(path), token) is long bytes)
                folders.Add((path, time, bytes));
        }

        var total = folders.Sum(f => f.Bytes);
        var remaining = total;
        var cutoff = settings.Days is int days ? now.AddDays(-days) : (DateTimeOffset?)null;
        foreach (var folder in folders.OrderBy(f => f.Time).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            var expired = folder.Time <= cutoff;
            var overLimit = remaining > settings.MaxBytes;
            if (!expired && !overLimit) break;
            remove.Add(folder.Path);
            remaining -= folder.Bytes;
        }
        return new(total, remove.Count, total - remaining);
    }

    // Count metadata too. Leave a whole snapshot alone if any part is linked.
    private static long? RecoveryBytes(DirectoryInfo folder, CancellationToken token)
    {
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        PathSafety.EnsureNoLinks(folder.FullName);
        long total = 0;
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            if (item is DirectoryInfo child)
            {
                if (RecoveryBytes(child, token) is not long bytes) return null;
                total = checked(total + bytes);
            }
            else
            {
                try { PathSafety.EnsureSingleLinkForWrite(item.FullName); }
                catch (SafetyException) { return null; }
                total = checked(total + ((FileInfo)item).Length);
            }
        }
        return total;
    }
}
