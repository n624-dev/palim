using System.Text.Json;
using System.Text.Json.Serialization;

namespace Palim.Core;

public enum BackupMode { Stopped, Running, Restoring, NeedsReview }

public sealed record BackupProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string SourceDirectory { get; init; }
    public required string BackupDirectory { get; init; }
    public required string StateDirectory { get; init; }
    public required string RecoveryDirectory { get; init; }
    /// <summary>Optional parent for this profile's snapshot store. Null uses local state storage.</summary>
    public string? SnapshotLocation { get; init; }
    public int QuietSeconds { get; init; } = 3;
    public int ScanIntervalSeconds { get; init; } = 300;
    public FileFilter Filter { get; init; } = new();
}

/// <summary>A scan in progress. Total is zero while files are still being compared.</summary>
public sealed record CopyProgress(int Done, int Total, string? CurrentFile);

public sealed class FileRecord
{
    public FileStamp? SourceStamp { get; set; }
    public FileStamp? DestinationStamp { get; set; }
    public string? BackupHash { get; set; }
    public long Length { get; set; }
    public DateTimeOffset? LastCopiedUtc { get; set; }
    public DateTimeOffset? DeletedFromSourceUtc { get; set; }
}

public sealed class BackupState
{
    public int SchemaVersion { get; set; } = 1;
    public string ProfileId { get; set; } = "";
    public string SourceDirectory { get; set; } = "";
    public string BackupDirectory { get; set; } = "";
    public string SourceIdentity { get; set; } = "";
    public string BackupIdentity { get; set; } = "";
    public bool Initialized { get; set; }
    public BackupMode Mode { get; set; } = BackupMode.Stopped;
    public DateTimeOffset? LastScanUtc { get; set; }
    public DateTimeOffset? LastSuccessfulScanUtc { get; set; }
    public List<PendingFile> PendingFiles { get; set; } = [];
    public MassChangeHold? MassChange { get; set; }
    public string? ApprovedMassChange { get; set; }
    public string? Notice { get; set; }
    public Dictionary<string, FileRecord> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Guid> InitialJournals { get; set; } = [];
    public List<string> Directories { get; set; } = [];
    public bool? HasIncompleteImports { get; set; }
    public List<HistoryEntry> PendingHistory { get; set; } = [];
    /// <summary>Names the only write journal that may be replayed onto this state.</summary>
    public Guid? SyncJournal { get; set; }
    /// <summary>Interrupted writes to compare with the destination once it can be read.</summary>
    public List<HistoryEntry> UnsettledWrites { get; set; } = [];
    public List<PendingRestore> PendingRestores { get; set; } = [];
    public HashSet<string> PurgedRecoveryFolders { get; set; } = [];
}

public sealed record PendingRestore(string PlanId, string ReceiptPath, int Applied, int Total);

public enum PendingCause { Other, InUse, AccessDenied }

public sealed record PendingFile(string RelativePath, string Reason, DateTimeOffset SinceUtc)
{
    // Before Cause was persisted, only these localized reasons identified transient holds.
    public PendingCause Cause { get; init; } = Reason switch
    {
        "ファイルが使用中です。" or "File in use." => PendingCause.InUse,
        "アクセスが拒否されました。" or "Access denied." => PendingCause.AccessDenied,
        _ => PendingCause.Other
    };

    internal bool NeedsAttention(InUseWarning warning, DateTimeOffset now)
    {
        var age = now - SinceUtc;
        if (Cause == PendingCause.AccessDenied) return age >= TimeSpan.FromMinutes(15);
        if (Cause != PendingCause.InUse) return true;
        return warning switch
        {
            InUseWarning.Immediately => true,
            InUseWarning.OneHour => age >= TimeSpan.FromHours(1),
            InUseWarning.EightHours => age >= TimeSpan.FromHours(8),
            InUseWarning.ThreeDays => age >= TimeSpan.FromDays(3),
            InUseWarning.Never => false,
            _ => age >= TimeSpan.FromHours(24)
        };
    }
}
public sealed record BackupStatus(bool Initialized, BackupMode Mode, int TrackedFiles,
    int RetainedDeleted, DateTimeOffset? LastScanUtc, string? Notice)
{
    public DateTimeOffset? LastSuccessfulScanUtc { get; init; }
    public IReadOnlyList<PendingFile> PendingFiles { get; init; } = [];
    public MassChangeHold? MassChange { get; init; }
    public IReadOnlyList<PendingRestore> PendingRestores { get; init; } = [];
    public int PendingCount => PendingFiles.Count;
}
public sealed record BackupOwner(string ProfileId, string SourceIdentity, string BackupIdentity);

public sealed record FileChange(string RelativePath, string Action, string? SourceHash, string? BackupHash)
{
    public PendingFile? Pending { get; init; }
    [JsonIgnore]
    public bool CanSelectForRestore => Pending == null;
}
public sealed record ScanResult(IReadOnlyList<FileChange> Changes, int Copied, int RetainedDeleted, DateTimeOffset CompletedUtc);
public sealed record SnapshotFile(string RelativePath, string Hash, long Length);
public sealed record RestoreItem(string RelativePath, string StagedHash, string? OriginalHash);
public sealed record RestorePlan(string Id, string InputDirectory, string StageDirectory, IReadOnlyList<RestoreItem> Items)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Local { get; init; }
}
public sealed class RestoreReceipt
{
    public required RestorePlan Plan { get; init; }
    public required string OriginalDirectory { get; init; }
    public List<string> Applied { get; init; } = [];
    public string? Error { get; set; }
    public string? Warning { get; set; }
    public bool Completed { get; set; }
}

public class SafetyException(string message) : IOException(message);
public sealed class DestinationChangedException(string message) : SafetyException(message);

public static class JsonFiles
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T Read<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new SafetyException(L.F($"管理ファイルが空です: {path}"));

    public static void Write<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Options);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }
}
