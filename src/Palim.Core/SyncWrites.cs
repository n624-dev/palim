using System.Text.Json;

namespace Palim.Core;

// A scan flushes one short intent before each destination write, and saves state.json once at
// the end instead of once per file. After a crash the intents finish what state.json missed.
//
// The state names the only journal that may be replayed onto it. Saving the outcome renames
// that journal in the same atomic write, so an old journal can never apply to newer records.
public sealed partial class BackupEngine
{
    private FileStream? writes;
    private HistoryEntry? writing;
    private long writeStart;
    private bool unsavedWrites; // The journal named by the state holds writes missing from state.json.

    private string WriteJournal(Guid id) => Path.Combine(profile.StateDirectory, $"sync-{id:N}.jsonl");

    /// <summary>Call after preserving the old version and before changing the destination.</summary>
    private void BeginWrite(HistoryEntry entry)
    {
        try
        {
            if (writes == null)
            {
                if (unsavedWrites || state.SyncJournal == null) Save();
                var id = state.SyncJournal!.Value;
                var path = WriteJournal(id);
                PathSafety.EnsureNoLinks(path);
                unsavedWrites = true;
                writes = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                JsonSerializer.Serialize(writes, id, JournalOptions);
                writes.WriteByte((byte)'\n');
            }
            writing = entry;
            writeStart = writes.Position;
            WriteEntry(writes, entry);
            writes.Flush(true);
        }
        catch (Exception error) { CopyError.At(error, entry.RelativePath, CopyLocation.Local); throw; }
    }

    // Every intent except the last must stand for a finished write.
    private void CancelWrite()
    {
        if (writing == null) return;
        writes!.SetLength(writeStart);
        writes.Position = writeStart;
        writes.Flush(true);
        writing = null;
    }

    private void CompleteWrite(FileRecord record)
    {
        var entry = writing!;
        writing = null;
        state.Files[entry.RelativePath] = record;
        state.PendingHistory.Add(entry);
        // The user already dealt with an earlier write whose outcome stayed unknown.
        foreach (var earlier in state.UnsettledWrites.Where(w => SamePath(w.RelativePath, entry.RelativePath)).ToArray())
            KeepPreserved(earlier);
    }

    private void CloseWrites()
    {
        writes?.Dispose();
        writes = null;
    }

    // Keep finished copies when a scan stops early. If saving fails too, the journal still has them.
    private void AbandonWrites()
    {
        if (writing != null) Unsettle(writing);
        writing = null;
        if (!unsavedWrites) return;
        try
        {
            CloseWrites();
            Save();
            FlushHistory();
        }
        catch (Exception error) when (IsReadError(error)) { LogError(error); }
    }

    private void ReplayWrites()
    {
        if (state.SyncJournal is not { } id) return;
        var path = WriteJournal(id);
        PathSafety.EnsureSingleLinkForWrite(path);
        if (!File.Exists(path)) return;
        unsavedWrites = true;
        var entries = new List<HistoryEntry>();
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            try
            {
                if (JsonSerializer.Deserialize<HistoryEntry>(line, JournalOptions) is { Hash: not null } entry
                    && !string.IsNullOrWhiteSpace(entry.RelativePath)) entries.Add(entry);
            }
            catch (JsonException) { } // A torn final intent never reached the destination.
        }
        if (entries.Count == 0) return;
        // The next intent is only written after the previous file was flushed and verified.
        // Only the last one may have stopped anywhere, so compare it with the destination later.
        var known = state.PendingHistory.ToHashSet();
        foreach (var entry in entries.SkipLast(1)) Confirm(entry, known);
        if (!known.Contains(entries[^1]) && !state.UnsettledWrites.Contains(entries[^1])) Unsettle(entries[^1]);
    }

    private void Confirm(HistoryEntry entry, HashSet<HistoryEntry>? known = null)
    {
        // Change known records in place: callers may be enumerating them.
        if (!state.Files.TryGetValue(entry.RelativePath, out var record))
            state.Files.Add(entry.RelativePath, record = new FileRecord());
        record.BackupHash = entry.Hash;
        record.Length = entry.Length;
        record.LastCopiedUtc = entry.TimeUtc;
        record.DeletedFromSourceUtc = null;
        record.SourceStamp = record.DestinationStamp = null;
        if (known == null || known.Add(entry)) state.PendingHistory.Add(entry);
    }

    private void Unsettle(HistoryEntry entry)
    {
        state.UnsettledWrites.Add(entry);
        // A drive pulled out while writing can hold new content under the old file times.
        if (state.Files.TryGetValue(entry.RelativePath, out var record)) record.DestinationStamp = null;
    }

    private void SettleWrite(string relative, string? hash)
    {
        // A missing file may only mean that the drive just went away.
        if (state.UnsettledWrites.Count == 0 || hash == null) return;
        foreach (var entry in state.UnsettledWrites.Where(w => SamePath(w.RelativePath, relative)).ToArray())
        {
            if (hash == entry.Hash)
            {
                state.UnsettledWrites.Remove(entry);
                Confirm(entry);
            }
            else if (hash == entry.PreservedHash) state.UnsettledWrites.Remove(entry); // Never overwritten.
            else KeepPreserved(entry); // Cut off midway, or changed since. The comparison asks for a review.
        }
    }

    // List the preserved version without claiming what the destination became.
    private void KeepPreserved(HistoryEntry entry)
    {
        state.UnsettledWrites.Remove(entry);
        if (entry.PreservedPath != null) state.PendingHistory.Add(OutcomeUnknown(entry));
    }

    private HistoryEntry OutcomeUnknown(HistoryEntry entry)
    {
        long length = 0;
        try { if (ResolvePreservedPath(entry) is { } path) length = new FileInfo(path).Length; }
        catch (Exception error) when (IsReadError(error)) { }
        return entry with { Hash = entry.PreservedHash, Length = length };
    }

    private void SettleWrites(PendingSet? held)
    {
        foreach (var relative in state.UnsettledWrites.Select(w => w.RelativePath).ToArray())
            TryDestinationHash(relative, held, out _);
    }

    // For reads that must also work while the destination is away.
    private void TrySettleWrites()
    {
        if (state.UnsettledWrites.Count == 0) return;
        try
        {
            ValidateRoots(true);
            SettleWrites(null);
        }
        catch (Exception error) when (IsReadError(error)) { }
    }

    // The rows are already saved in the state, so a crash here can neither lose nor repeat them.
    private void FlushHistory()
    {
        if (state.PendingHistory.Count == 0) return;
        try { AppendHistory(state.PendingHistory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            var first = state.PendingHistory[0].RelativePath;
            LogError(error);
            Log(L.F($"履歴を記録できませんでした: {first} ({CopyError.Describe(error, first, CopyLocation.Local)})"));
            return;
        }
        state.PendingHistory.Clear();
        Save();
    }
}
