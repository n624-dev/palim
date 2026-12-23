using System.Text.Json;

namespace Palim.Core;

public sealed record FolderSnapshot(string Id, DateTimeOffset CreatedUtc, IReadOnlyList<SnapshotFile> Files)
{
    /// <summary>Files that could not be read when this state was saved, so it does not hold them.</summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];
}

/// <summary>Some files cannot be read now. Saving again with skipUnreadable leaves only those out.</summary>
public sealed class SnapshotIncompleteException(IReadOnlyList<PendingFile> files)
    : SafetyException(L.T("作業元をすべて読み取れないため、スナップショットを保存できません。"))
{
    public IReadOnlyList<PendingFile> Files { get; } = files;
}

public sealed record SnapshotList(IReadOnlyList<FolderSnapshot> Snapshots, IReadOnlyList<string> DamagedManifests);

public sealed partial class FolderCatalog
{
    internal static void ValidateSnapshotLocation(BackupProfile profile, IReadOnlyList<BackupProfile> others, bool local = false)
    {
        static string[] Roots(BackupProfile p) =>
            [p.SourceDirectory, p.BackupDirectory, p.StateDirectory, p.RecoveryDirectory];

        var roots = Roots(profile);
        if (profile.SnapshotLocation is string location)
        {
            PathSafety.ValidateRoots([.. roots, location], local ? PathSafety.Normalize(profile.BackupDirectory) : null);
            if (File.Exists(location)) throw SnapshotStore.Invalid();
        }
        var store = SnapshotStore.DirectoryFor(profile);
        PathSafety.EnsureNoLinks(store);
        if (File.Exists(store)) throw SnapshotStore.Invalid();
        static bool Overlaps(string a, string b) => PathSafety.Within(a, b) || PathSafety.Within(b, a);
        foreach (var other in others)
        {
            if (profile.Id == other.Id) continue;
            var otherStore = SnapshotStore.DirectoryFor(other);
            if (Roots(other).Any(path => Overlaps(profile.SnapshotLocation ?? store, path))
                || roots.Any(path => Overlaps(other.SnapshotLocation ?? otherStore, path))
                || Overlaps(store, otherStore))
                throw new SafetyException(L.T("スナップショットの保存場所がほかのフォルダーと重なっています。"));
        }
    }
}

public sealed partial class FolderSession
{
    /// <summary>Switch stores without moving or deleting existing snapshots.</summary>
    public async Task ChangeSnapshotLocationAsync(string? location)
    {
        var updated = Profile with { SnapshotLocation = location == null ? null : PathSafety.Normalize(location) };
        catalog.Update(updated);
        var resume = IsRunning;
        await CloseAsync();
        Profile = updated;
        Open();
        if (resume) await StartAsync();
        Changed?.Invoke();
    }
}

public sealed partial class BackupEngine
{
    public string SnapshotDirectory => SnapshotStore.DirectoryFor(profile);

    private SnapshotStore OpenSnapshots()
    {
        FolderCatalog.ValidateSnapshotLocation(profile, catalog?.Profiles ?? [], local: true);
        return new SnapshotStore(profile);
    }

    private Task<T> WithSnapshots<T>(Func<SnapshotStore, T> action, CancellationToken token) => Task.Run(async () =>
    {
        await gate.WaitAsync(token);
        try { return action(OpenSnapshots()); }
        finally { gate.Release(); }
    }, token);

    public Task<FolderSnapshot> CreateSnapshotAsync(CancellationToken token = default, bool skipUnreadable = false) => WithSnapshots(store =>
    {
        var identity = PathSafety.DirectoryIdentity(profile.SourceDirectory);
        if (state.Initialized && identity != state.SourceIdentity)
            throw new SafetyException(L.T("作業元のフォルダーが入れ替わっています。自動処理を中止します。"));
        var inventory = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
        if (inventory.PendingFiles.Count != 0 && !skipUnreadable)
            throw new SnapshotIncompleteException(inventory.PendingFiles);
        return store.Save(inventory.Files.Values.ToArray(), identity, token,
            inventory.PendingFiles.Select(f => f.RelativePath).ToArray());
    }, token);

    public Task<IReadOnlyList<FolderSnapshot>> ListSnapshotsAsync(CancellationToken token = default) =>
        WithSnapshots(store => store.List(token).Snapshots, token);

    /// <summary>DamagedManifests contains filenames, including the extension.</summary>
    public Task<SnapshotList> ListSnapshotsWithDiagnosticsAsync(CancellationToken token = default) =>
        WithSnapshots(store => store.List(token), token);

    public Task DeleteSnapshotAsync(string id, CancellationToken token = default) =>
        WithSnapshots(store => store.Delete(id, token), token);

    /// <summary>Null selects all files. Begin restore first, then review and apply the returned plan.</summary>
    public Task<RestorePlan> PrepareSnapshotRestoreAsync(string id, IEnumerable<string>? relativePaths = null,
        CancellationToken token = default) =>
        Task.Run(() => PrepareAsync(relativePaths, null, null, token, id ?? throw SnapshotStore.Invalid()), token);
}

// The engine gate and the profile's application lock serialize publication and collection.
// The manifest's own SHA-256 is its ID, so a damaged manifest cannot silently drop references.
internal sealed class SnapshotStore(BackupProfile profile)
{
    // Even identical captures in the same clock tick need distinct IDs.
    private sealed record Manifest(Guid CaptureId, string ProfileId, DateTimeOffset CreatedUtc, SnapshotFile[] Files,
        string[]? Skipped = null);

    internal static string DirectoryFor(BackupProfile profile) => profile.SnapshotLocation is string location
        ? Path.Combine(PathSafety.Normalize(location), "Palim-" + profile.Id)
        : Path.Combine(profile.StateDirectory, "snapshots");

    private readonly string root = DirectoryFor(profile);
    internal string Blobs => PathSafety.Resolve(root, "blobs");
    private string Manifests => PathSafety.Resolve(root, "manifests");
    internal static SafetyException Invalid() => new(L.T("スナップショットのデータが不正です。"));

    private static bool IsHash(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private string ManifestPath(string id) => IsHash(id) ? PathSafety.Resolve(Manifests, id + ".json") : throw Invalid();

    internal FolderSnapshot Read(string id)
    {
        using var stream = FileInventory.OpenStable(ManifestPath(id));
        if (FileInventory.Hash(stream) != id) throw Invalid();
        var manifest = JsonSerializer.Deserialize<Manifest>(stream, JsonFiles.Options);
        if (manifest?.ProfileId != profile.Id || manifest.Files == null) throw Invalid();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file == null || !IsHash(file.Hash) || file.Length < 0 || !seen.Add(file.RelativePath)) throw Invalid();
            PathSafety.ValidateRelative(file.RelativePath);
        }
        return new FolderSnapshot(id, manifest.CreatedUtc, manifest.Files) { Skipped = manifest.Skipped ?? [] };
    }

    internal SnapshotList List(CancellationToken token)
    {
        var directory = Manifests;
        if (!Directory.Exists(directory) && !File.Exists(directory)) return new([], []);
        var damaged = new List<string>();
        var snapshots = new List<FolderSnapshot>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (Path.GetExtension(path) != ".json") throw Invalid();
                PathSafety.EnsureSingleLinkForWrite(path);
                snapshots.Add(Read(Path.GetFileNameWithoutExtension(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException or JsonException)
            {
                damaged.Add(Path.GetFileName(path));
            }
        }
        return new(snapshots.OrderByDescending(s => s.CreatedUtc).ToArray(), damaged);
    }

    internal FolderSnapshot Save(SnapshotFile[] files, string identity, CancellationToken token, string[] skipped)
    {
        var blobs = Directory.CreateDirectory(Blobs).FullName;
        Directory.CreateDirectory(Manifests);
        foreach (var file in files.DistinctBy(f => f.Hash))
        {
            token.ThrowIfCancellationRequested();
            var target = PathSafety.Resolve(blobs, file.Hash);
            if (File.Exists(target))
            {
                if (FileInventory.HashIfExists(target) != file.Hash) throw Invalid();
                continue;
            }
            var name = Guid.NewGuid().ToString("N") + ".tmp";
            FileInventory.TryCapture(profile.SourceDirectory, name, blobs, file.Hash, null, file.RelativePath);
            File.Move(PathSafety.Resolve(blobs, name), target);
        }

        token.ThrowIfCancellationRequested();
        if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != identity)
            throw new SafetyException(L.T("作業元のフォルダーが入れ替わっています。自動処理を中止します。"));
        var manifest = new Manifest(Guid.NewGuid(), profile.Id, DateTimeOffset.UtcNow, files, skipped.Length > 0 ? skipped : null);
        var temporary = PathSafety.Resolve(root, manifest.CaptureId.ToString("N") + ".tmp");
        string id;
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            JsonSerializer.Serialize(output, manifest, JsonFiles.Options);
            output.Flush(true);
            id = FileInventory.Hash(output);
        }
        File.Move(temporary, ManifestPath(id));
        return new FolderSnapshot(id, manifest.CreatedUtc, files) { Skipped = skipped };
    }

    internal bool Delete(string id, CancellationToken token)
    {
        // Finish reading every manifest before removing anything. Only collect blobs owned
        // by the deleted snapshot, never unrelated files in a user-selected directory.
        var (snapshots, damaged) = List(token);
        if (damaged.Count != 0) throw Invalid();
        var removed = snapshots.SingleOrDefault(s => s.Id == id) ?? throw Invalid();
        var keep = snapshots.Where(s => s.Id != id).SelectMany(s => s.Files).Select(f => f.Hash).ToHashSet();
        var garbage = new List<string>();
        foreach (var hash in removed.Files.Select(f => f.Hash).Except(keep))
        {
            token.ThrowIfCancellationRequested();
            var path = PathSafety.Resolve(Blobs, hash);
            PathSafety.EnsureSingleLinkForWrite(path);
            if (FileInventory.HashIfExists(path) == hash) garbage.Add(path);
        }
        var manifest = ManifestPath(id);
        PathSafety.EnsureSingleLinkForWrite(manifest);
        token.ThrowIfCancellationRequested();
        File.Delete(manifest);
        foreach (var path in garbage)
        {
            PathSafety.EnsureSingleLinkForWrite(path);
            File.Delete(path);
        }
        return true;
    }
}
