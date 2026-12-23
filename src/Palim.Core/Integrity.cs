using System.Security.Cryptography;

namespace Palim.Core;

public enum IntegrityProblemKind { Missing, Changed, Unreadable }

public sealed record IntegrityProblem(string RelativePath, IntegrityProblemKind Kind, HistoryEntry? History);

public sealed record IntegrityReport(int DestinationCount, int HistoryCount, bool HistoryComplete,
    IReadOnlyList<IntegrityProblem> Problems)
{
    public int VerifiedCount => DestinationCount + HistoryCount - Problems.Count;
    public int MissingCount => Problems.Count(p => p.Kind == IntegrityProblemKind.Missing);
    public int ChangedCount => Problems.Count(p => p.Kind == IntegrityProblemKind.Changed);
    public int UnreadableCount => Problems.Count(p => p.Kind == IntegrityProblemKind.Unreadable);
}

public sealed partial class BackupEngine
{
    public async Task<IntegrityReport> VerifyIntegrityAsync(IProgress<CopyProgress>? progress = null, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => VerifyFilesAsync(progress, token), token).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<IntegrityReport> VerifyFilesAsync(IProgress<CopyProgress>? progress, CancellationToken token)
    {
        TrySettleWrites();
        // Never create a journal or use freshly imported hashes as verification evidence.
        var history = new List<HistoryEntry>();
        var complete = state.PendingHistory.Count == 0 && state.UnsettledWrites.Count == 0;
        try
        {
            PathSafety.EnsureSingleLinkForWrite(JournalPath);
            foreach (var entry in ReadJournal(token))
            {
                if (entry == null || (entry.PreservedPath == null) != (entry.PreservedHash == null)) complete = false;
                else if (entry.PreservedPath != null && !state.PurgedRecoveryFolders.Contains(
                    entry.PreservedPath.Split(['/', '\\'], 2)[0])) history.Add(entry);
            }
        }
        catch (Exception error) when (IsReadError(error)) { complete = false; }

        foreach (var entry in state.PendingHistory)
            if (entry.PreservedPath != null && !history.Contains(entry)) history.Add(entry);

        var problems = new List<IntegrityProblem>();
        var destinations = state.Files.Values.Count(record => record.BackupHash != null);
        var total = destinations + history.Count;
        var done = 0;
        foreach (var (relative, record) in state.Files)
            if (record.BackupHash != null) await CheckAsync(relative, record.BackupHash, null);
        foreach (var entry in history)
            await CheckAsync(entry.RelativePath, entry.PreservedHash!, entry);
        token.ThrowIfCancellationRequested();
        progress?.Report(new CopyProgress(done, total, null));
        return new IntegrityReport(destinations, history.Count, complete, problems);

        async Task CheckAsync(string relative, string expected, HistoryEntry? entry)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new CopyProgress(done, total, entry?.PreservedPath ?? relative));
            try
            {
                var path = entry == null ? PathSafety.Resolve(profile.BackupDirectory, relative) : ResolvePreservedPath(entry);
                if (path == null) problems.Add(new(relative, IntegrityProblemKind.Unreadable, entry));
                else
                {
                    PathSafety.EnsureSingleLinkForWrite(path);
                    using var input = FileInventory.OpenStable(path);
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token));
                    if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                        problems.Add(new(relative, IntegrityProblemKind.Changed, entry));
                }
            }
            catch (Exception error) when (IsReadError(error))
            {
                var kind = error is FileNotFoundException or DirectoryNotFoundException
                    ? IntegrityProblemKind.Missing : IntegrityProblemKind.Unreadable;
                problems.Add(new(relative, kind, entry));
            }
            done++;
        }
    }

    private static bool IsReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException;
}
