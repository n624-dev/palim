namespace Palim.Core;

public sealed partial class FolderCatalog
{
    private volatile BackupProfile[] active = [];

    internal IReadOnlyList<BackupProfile> ActiveProfiles => active;

    private void RefreshProfiles()
    {
        active = [.. data.Folders];
        profiles = [.. active, .. data.Removed];
    }

    /// <summary>Propose another copy of an active folder. Call Add to register the checked pair.</summary>
    public BackupProfile ProposeDestination(string profileId, string destination, FileFilter? filter = null)
    {
        var current = data.Folders.FirstOrDefault(p => p.Id == profileId)
            ?? throw new SafetyException(L.T("一覧にないフォルダーです。"));
        return Propose(current.SourceDirectory, destination, filter ?? current.Filter);
    }

    /// <summary>Include the destination when active folders share a name, even across different sources.</summary>
    public string DisplayName(BackupProfile profile)
    {
        var name = FolderName(profile);
        return active.Any(p => p.Id != profile.Id && Same(FolderName(p), name))
            ? L.F($"{name} → {profile.BackupDirectory}") : name;
    }

    /// <summary>The folder's own name, for places that show the destination next to it.</summary>
    public static string FolderName(BackupProfile profile)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(profile.SourceDirectory));
        return name.Length == 0 ? profile.SourceDirectory : name;
    }

    private void ValidatePair(BackupProfile profile, BackupProfile? replacing = null)
    {
        PathSafety.Validate(profile);
        ValidateSnapshotLocation(profile, profiles);
        CheckRecoveryRoots(profile);
        var source = profile.SourceDirectory;
        var destination = profile.BackupDirectory;
        static bool Overlaps(string a, string b) => PathSafety.Within(a, b) || PathSafety.Within(b, a);

        foreach (var other in data.Folders)
        {
            if (ReferenceEquals(other, replacing)) continue;
            // Only identical sources may overlap. Within also resolves mapped drives.
            if (Same(profile.Id, other.Id)
                || PathSafety.Within(source, other.SourceDirectory) != PathSafety.Within(other.SourceDirectory, source)
                || Overlaps(source, other.BackupDirectory) || Overlaps(destination, other.SourceDirectory)
                || Overlaps(destination, other.BackupDirectory)
                || Overlaps(profile.StateDirectory, other.StateDirectory)
                || Overlaps(profile.StateDirectory, other.RecoveryDirectory)
                || Overlaps(profile.RecoveryDirectory, other.StateDirectory)
                || Overlaps(profile.RecoveryDirectory, other.RecoveryDirectory))
                throw new SafetyException(L.F($"ほかのバックアップと重なっています: {DisplayName(other)}"));
        }
    }
}
