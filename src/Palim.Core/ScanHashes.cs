namespace Palim.Core;

public sealed partial class BackupEngine
{
    private DateTimeOffset? lastFullScanUtc;

    public Task<ScanResult> SyncAsync(CancellationToken token = default) => SyncCoreAsync(false, token);

    public Task<ScanResult> FullSyncAsync(CancellationToken token = default) => SyncCoreAsync(true, token);

    private bool BeginScan(bool force)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && lastFullScanUtc is { } last && now >= last && now - last < TimeSpan.FromDays(1))
            return false;

        // Even files held or excluded during this pass must be hashed when they return.
        lastFullScanUtc = null;
        foreach (var record in state.Files.Values)
            record.SourceStamp = record.DestinationStamp = null;
        return true;
    }
}

public sealed record FileStamp(long Length, DateTime LastWriteUtc)
{
    internal static FileStamp Read(FileStream input) =>
        new(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
}

internal sealed class ScanHashes(Dictionary<string, FileRecord> records)
{
    private readonly Dictionary<string, FileStamp> sources = new(StringComparer.OrdinalIgnoreCase);

    public string Source(string relative, FileStream input)
    {
        var stamp = FileStamp.Read(input);
        if (records.TryGetValue(relative, out var record) && record.BackupHash != null && record.SourceStamp == stamp)
            return record.BackupHash;

        var hash = FileInventory.Hash(input);
        sources.Add(relative, stamp);
        return hash;
    }

    // Only associate a source stamp with the backup hash after successful comparison or copy.
    public void ConfirmSource(string relative, FileRecord record)
    {
        if (sources.TryGetValue(relative, out var stamp)) record.SourceStamp = stamp;
    }

    public static string Destination(FileRecord record, FileStream input)
    {
        var stamp = FileStamp.Read(input);
        if (record.BackupHash != null && record.DestinationStamp == stamp) return record.BackupHash;
        var hash = FileInventory.Hash(input);
        if (hash == record.BackupHash) record.DestinationStamp = stamp;
        return hash;
    }
}
