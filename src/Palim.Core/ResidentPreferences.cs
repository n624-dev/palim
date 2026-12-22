namespace Palim.Core;

/// <summary>
/// Remembers that the user left the backup running, so a resident launch can resume it.
/// The engine still resets a persisted Running mode on load; resuming goes through the usual checks.
/// </summary>
public sealed record ResidentPreferences
{
    public string ProfileId { get; init; } = "";
    public bool ResumeBackup { get; init; }

    public static bool ShouldResume(string path, string profileId, BackupStatus status)
    {
        if (status.MassChange != null || !status.Initialized || status.Mode != BackupMode.Stopped || !File.Exists(path)) return false;
        PathSafety.EnsureNoLinks(path);
        var saved = JsonFiles.Read<ResidentPreferences>(path);
        return saved.ResumeBackup && saved.ProfileId == profileId;
    }

    public static void Save(string path, string profileId, bool resumeBackup)
    {
        PathSafety.EnsureSingleLinkForWrite(path);
        JsonFiles.Write(path, new ResidentPreferences { ProfileId = profileId, ResumeBackup = resumeBackup });
    }
}
