using System.Text.Json;

namespace Palim.Core;

public sealed class TakeoverPreview
{
    public BackupProfile Profile { get; }
    public BackupOwner Owner { get; }
    public IReadOnlyList<string> ToRestore { get; }
    public IReadOnlyList<string> Conflicts { get; }
    public IReadOnlyList<string> Identical { get; }

    internal FolderCatalog Catalog { get; }
    internal BackupOwner NewOwner { get; }
    internal string MarkerHash { get; }
    internal FileInventory Inventory { get; }

    internal TakeoverPreview(FolderCatalog catalog, BackupProfile profile, BackupOwner owner, BackupOwner newOwner, string markerHash,
        FileInventory inventory, List<string> restore, List<string> conflicts, List<string> identical)
    {
        Catalog = catalog;
        Profile = profile;
        Owner = owner;
        NewOwner = newOwner;
        MarkerHash = markerHash;
        Inventory = inventory;
        ToRestore = restore.AsReadOnly();
        Conflicts = conflicts.AsReadOnly();
        Identical = identical.AsReadOnly();
    }
}

public sealed record PendingTakeover(string Id, string SourceDirectory, string BackupDirectory, string SourceIdentity);

public sealed partial class FolderCatalog
{
    // The new profile is not registered until after Claim. Keep its hold
    // independently of folders.json so existing sessions also see a crash.
    private string HoldPath(string id) => Path.Combine(AppDirectory, $"takeover-{id}.json");

    public IReadOnlyList<PendingTakeover> PendingTakeovers
    {
        get
        {
            PathSafety.EnsureNoLinks(AppDirectory);
            if (!Directory.Exists(AppDirectory)) return [];
            var holds = new List<PendingTakeover>();
            foreach (var file in Directory.EnumerateFiles(AppDirectory, "takeover-*.json"))
            {
                PathSafety.EnsureSingleLinkForWrite(file);
                var hold = JsonFiles.Read<PendingTakeover>(file);
                if (!Guid.TryParseExact(hold.Id, "N", out _) || file != HoldPath(hold.Id)) throw Changed();
                holds.Add(hold);
            }
            return holds;
        }
    }

    internal bool HasPendingTakeover(BackupProfile profile) => PendingTakeovers.Any(hold =>
        Same(hold.SourceDirectory, profile.SourceDirectory)
        || hold.SourceIdentity == PathSafety.DirectoryIdentity(profile.SourceDirectory));

    public void ConfirmPartialTakeover(PendingTakeover reviewed)
    {
        if (!PendingTakeovers.Contains(reviewed)) throw Changed();
        // A live takeover still owns its private engine. Only failed attempts
        // can be acknowledged, even from another catalog instance.
        var path = Path.Combine(AppDirectory, "profiles", reviewed.Id, "state", "application.lock");
        PathSafety.EnsureSingleLinkForWrite(path);
        using var guard = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ReleaseTakeover(reviewed);
    }

    private void ReleaseTakeover(PendingTakeover hold)
    {
        var file = HoldPath(hold.Id);
        PathSafety.EnsureSingleLinkForWrite(file);
        if (JsonFiles.Read<PendingTakeover>(file) != hold) throw Changed();
        File.Delete(file);
    }

    private const string StagePrefix = ".msys-backup-takeover-";

    // A crash before a same-volume rename may leave an unpublished file. Never copy or delete it.
    internal static bool IsTakeoverStage(string relative) =>
        relative.StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase)
        && relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        && relative.Length == StagePrefix.Length + 36
        && Guid.TryParseExact(relative.AsSpan(StagePrefix.Length, 32), "N", out _);

    public BackupOwner? DetectTakeover(string destination)
    {
        var marker = Path.Combine(PathSafety.Normalize(destination), PathSafety.MarkerName);
        try { return ReadOwner(marker).Owner; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private (BackupOwner Owner, string Hash) ReadOwner(string marker)
    {
        PathSafety.EnsureSingleLinkForWrite(marker);
        using var input = FileInventory.OpenStable(marker);
        var owner = JsonSerializer.Deserialize<BackupOwner>(input, JsonFiles.Options);
        if (owner == null || !Guid.TryParseExact(owner.ProfileId, "N", out _)
            || string.IsNullOrWhiteSpace(owner.SourceIdentity) || string.IsNullOrWhiteSpace(owner.BackupIdentity))
            throw new SafetyException(L.T("コピー先の所有情報が一致しません。"));
        if (Folders.Any(p => Same(p.Id, owner.ProfileId)))
            throw new SafetyException(L.T("コピー先は登録済みのバックアップに使用されています。"));
        return (owner, FileInventory.Hash(input));
    }

    public Task<TakeoverPreview> PreviewTakeoverAsync(string source, string destination, FileFilter filter,
        CancellationToken token = default)
    {
        // Never attach an old, removed profile's state to a newly adopted destination.
        var profile = Propose(source, destination, filter, false);
        return Task.Run(() => Inspect(profile, token), token);
    }

    private TakeoverPreview Inspect(BackupProfile profile, CancellationToken token)
    {
        var source = profile.SourceDirectory;
        var destination = profile.BackupDirectory;
        var owner = new BackupOwner(profile.Id, PathSafety.DirectoryIdentity(source), PathSafety.DirectoryIdentity(destination));
        var (old, hash) = ReadOwner(Path.Combine(destination, PathSafety.MarkerName));
        var inventory = FileInventory.Read(destination, token, profile.Filter, new PendingSet([]), destination: true);
        if (inventory.PendingFiles.Count != 0)
            throw new SafetyException(L.T("コピー先をすべて読み取れないため、引き継ぎを中止しました。"));
        var restore = new List<string>();
        var conflicts = new List<string>();
        var identical = new List<string>();
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in inventory.Directories)
            if (blocked.Contains(Path.GetDirectoryName(directory)!) || File.Exists(PathSafety.Resolve(source, directory)))
                blocked.Add(directory);
        foreach (var (relative, file) in inventory.Files)
        {
            token.ThrowIfCancellationRequested();
            if (blocked.Contains(Path.GetDirectoryName(relative)!))
            {
                conflicts.Add(relative);
                continue;
            }
            var target = PathSafety.Resolve(source, relative);
            if (Directory.Exists(target))
                conflicts.Add(relative);
            else if (FileInventory.HashIfExists(target) is not { } existing) restore.Add(relative);
            else if (existing == file.Hash) identical.Add(relative);
            else conflicts.Add(relative);
        }
        return new TakeoverPreview(this, profile, old, owner, hash, inventory, restore, conflicts, identical);
    }

    /// <summary>Call only after confirmation. Returns null after restoring safe files if conflicts still need resolution.</summary>
    public async Task<BackupProfile?> ApplyTakeoverAsync(TakeoverPreview preview, bool restoreFiles,
        CancellationToken token = default)
    {
        var profile = preview.Profile;
        if (preview.Catalog != this) throw Changed();
        if (!restoreFiles && (preview.ToRestore.Count != 0 || preview.Conflicts.Count != 0))
            throw new SafetyException(L.T("復元せずに引き継ぐには、コピー先の全ファイルが作業元と一致する必要があります。"));
        using var engine = new BackupEngine(profile, this, maintenance: false);
        using var lease = await engine.LockSourceAsync(token);
        var hold = new PendingTakeover(profile.Id, profile.SourceDirectory, profile.BackupDirectory, preview.NewOwner.SourceIdentity);
        var adopted = await Task.Run(() =>
        {
            CheckRegistration(preview);
            CheckPreview(preview, token, false);
            if (preview.ToRestore.Count > 0)
            {
                var path = HoldPath(hold.Id);
                PathSafety.EnsureNoLinks(path);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                JsonFiles.Write(temporary, hold);
                File.Move(temporary, path);
            }
            foreach (var relative in preview.ToRestore)
            {
                token.ThrowIfCancellationRequested();
                RestoreMissing(profile, preview.Inventory.Files[relative]);
            }
            if (preview.Conflicts.Count != 0) return false;
            engine.PrepareTakeover(preview, token);
            CheckPreview(preview, token, true);
            Claim(preview, token);
            return true;
        }, token);
        if (adopted)
        {
            var updated = data with { Folders = [.. Folders, profile] };
            Save(updated);
            data = updated;
            RefreshProfiles();
        }
        // All confirmed files were restored, even if previewed conflicts
        // prevented registration. Exceptions leave the hold in place.
        if (preview.ToRestore.Count > 0) ReleaseTakeover(hold);
        if (!adopted) return null;
        return profile;
    }

    private static SafetyException Changed() => new(L.T("引き継ぎの確認後に変更がありました。もう一度確認してください。"));

    private void CheckRegistration(TakeoverPreview preview)
    {
        // A second catalog instance may have registered the owner since the preview.
        var latest = new FolderCatalog(AppDirectory);
        if (JsonSerializer.Serialize(latest.data, JsonFiles.Options) != JsonSerializer.Serialize(data, JsonFiles.Options))
            throw Changed();
        var profile = preview.Profile;
        latest.Propose(profile.SourceDirectory, profile.BackupDirectory, profile.Filter);
        if (latest.Folders.Any(p => Same(p.Id, preview.Owner.ProfileId)))
            throw new SafetyException(L.T("コピー先は登録済みのバックアップに使用されています。"));
    }

    private void CheckPreview(TakeoverPreview preview, CancellationToken token, bool restored)
    {
        var current = Inspect(preview.Profile, token);
        if (preview.MarkerHash != current.MarkerHash || preview.NewOwner != current.NewOwner
            || !preview.Inventory.Files.Values.SequenceEqual(current.Inventory.Files.Values)
            || !preview.Inventory.Directories.SequenceEqual(current.Inventory.Directories)
            || !preview.Conflicts.SequenceEqual(current.Conflicts)
            || (restored ? current.ToRestore.Count != 0 : !preview.ToRestore.SequenceEqual(current.ToRestore)))
            throw Changed();
    }

    private static void RestoreMissing(BackupProfile profile, SnapshotFile file)
    {
        var target = PathSafety.Resolve(profile.SourceDirectory, file.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var path = PathSafety.Resolve(profile.BackupDirectory, file.RelativePath);
        PathSafety.EnsureSingleLinkForWrite(path);
        using var input = FileInventory.OpenStable(path);
        PublishMissing(input, profile.SourceDirectory, file.RelativePath, file.Hash);
    }

    // Keep interrupted writes under the reserved name skipped by FileInventory.
    internal static void PublishMissing(Stream input, string root, string relative, string expectedHash,
        Func<string, string?, Action>? beforePublish = null)
    {
        var stage = Path.Combine(root, $"{StagePrefix}{Guid.NewGuid():N}.tmp");
        using var output = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
        Action? undoIntent = null;
        var recording = false;
        try
        {
            input.CopyTo(output);
            output.Flush(true);
            if (FileInventory.Hash(output) != expectedHash) throw new SafetyException(L.T("コピー後の照合に失敗しました。"));
            if (beforePublish != null)
            {
                var fileId = FileStamp.Read(output).FileId;
                recording = true;
                undoIntent = beforePublish(Path.GetFileName(stage), fileId);
                recording = false;
            }
            if (!PathSafety.StillAtPath(output)) throw new SafetyException(L.T("コピー後の照合に失敗しました。"));
            File.Move(stage, PathSafety.Resolve(root, relative), overwrite: false);
        }
        catch
        {
            // An outstanding initial-copy intent needs its stage as evidence of failure.
            if (recording) throw;
            undoIntent?.Invoke();
            try
            {
                if (PathSafety.StillAtPath(output)) File.Delete(stage);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private void Claim(TakeoverPreview preview, CancellationToken token)
    {
        var profile = preview.Profile;
        var marker = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
        var recovery = Path.Combine(profile.RecoveryDirectory, $"takeover-{Guid.NewGuid():N}");
        PathSafety.EnsureNoLinks(recovery);
        Directory.CreateDirectory(recovery);
        using (var input = FileInventory.OpenStable(marker))
        using (var output = new FileStream(Path.Combine(recovery, PathSafety.MarkerName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(true);
            if (FileInventory.Hash(output) != preview.MarkerHash) throw Changed();
        }
        var stage = Path.Combine(profile.BackupDirectory, $"{StagePrefix}{Guid.NewGuid():N}.tmp");
        using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, preview.NewOwner, JsonFiles.Options);
            output.Flush(true);
        }
        token.ThrowIfCancellationRequested();
        CheckRegistration(preview);
        if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != preview.NewOwner.SourceIdentity
            || PathSafety.DirectoryIdentity(profile.BackupDirectory) != preview.NewOwner.BackupIdentity) throw Changed();
        PathSafety.EnsureSingleLinkForWrite(stage);
        if (ReadOwner(marker).Hash != preview.MarkerHash) throw Changed();

        // Keep the actual displaced bytes too if another writer raced the last check.
        var displaced = Path.Combine(profile.BackupDirectory, $"{StagePrefix}{Guid.NewGuid():N}.tmp");
        File.Replace(stage, marker, displaced);
        PathSafety.EnsureSingleLinkForWrite(displaced);
        if (FileInventory.HashIfExists(displaced) != preview.MarkerHash) throw Changed();
        File.Delete(displaced);
    }
}

public sealed partial class BackupEngine
{
    // The profile is new and still private to the catalog. Only verified pairs become tracked.
    // Source-only files will be added by the first normal sync.
    internal void PrepareTakeover(TakeoverPreview preview, CancellationToken token)
    {
        if (File.Exists(statePath)) throw new SafetyException(L.T("初回コピーは完了しています。"));
        var source = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
        if (source.PendingFiles.Count != 0)
            throw new SafetyException(L.T("作業元をすべて読み取れないため、引き継ぎを中止しました。"));
        EnsureJournal(token);
        var checkpoint = NewRecoveryFolder("initial-source");
        var snapshot = new List<SnapshotFile>();
        foreach (var relative in source.Files.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!preview.Inventory.Files.TryGetValue(relative, out var backup)) continue;
            snapshot.Add(FileInventory.Capture(profile.SourceDirectory, relative, checkpoint, backup.Hash));
            Record(relative, HistoryKind.Added, backup.Hash, backup.Length,
                PathSafety.Resolve(checkpoint, relative), backup.Hash);
            state.Files[relative] = new FileRecord
            {
                BackupHash = backup.Hash, Length = backup.Length, LastCopiedUtc = DateTimeOffset.UtcNow
            };
        }
        JsonFiles.Write(Path.Combine(checkpoint, ".msys-backup-snapshot.json"), snapshot);
        state.SourceIdentity = preview.NewOwner.SourceIdentity;
        state.BackupIdentity = preview.NewOwner.BackupIdentity;
        state.Directories = source.Directories.ToList();
        state.Initialized = true;
        state.Mode = BackupMode.Stopped;
        Save();
    }
}
