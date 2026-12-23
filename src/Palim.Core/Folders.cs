namespace Palim.Core;

public enum InUseWarning { Immediately, OneHour, EightHours, TwentyFourHours, ThreeDays, Never }

public sealed record CatalogData
{
    public InUseWarning InUseWarning { get; init; } = InUseWarning.TwentyFourHours;
    public RetentionSettings? Retention { get; init; }
    public McpPermission McpPermission { get; init; }
    public int SchemaVersion { get; init; } = 1;
    public MassChangeSensitivity MassChangeSensitivity { get; init; } = MassChangeSensitivity.Normal;
    public List<BackupProfile> Folders { get; init; } = [];
    /// <summary>Folders taken off the list. Re-adding the same pair reuses its identity and recovery data.</summary>
    public List<BackupProfile> Removed { get; init; } = [];
}

/// <summary>The list of backed-up folders, stored in folders.json in the application directory.</summary>
public sealed partial class FolderCatalog
{
    private readonly string path;
    private volatile CatalogData data;
    // Background maintenance must not enumerate the lists while the UI edits them.
    private volatile BackupProfile[] profiles = [];
    internal IReadOnlyList<BackupProfile> Profiles => profiles;
    public RetentionSettings Retention => data.Retention!;
    public string AppDirectory { get; }
    public IReadOnlyList<BackupProfile> Folders => data.Folders;

    public InUseWarning InUseWarning
    {
        get => data.InUseWarning;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            var updated = data with { InUseWarning = value };
            Save(updated);
            data = updated;
        }
    }

    public MassChangeSensitivity MassChangeSensitivity
    {
        get => data.MassChangeSensitivity;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            var updated = data with { MassChangeSensitivity = value };
            Save(updated);
            data = updated;
        }
    }

    public FolderCatalog(string appDirectory)
    {
        AppDirectory = PathSafety.Normalize(appDirectory);
        path = Path.Combine(AppDirectory, "folders.json");
        PathSafety.EnsureNoLinks(path);
        var old = Path.Combine(AppDirectory, "settings.json");
        if (File.Exists(path))
        {
            data = JsonFiles.Read<CatalogData>(path);
            if (data.SchemaVersion != 1) throw new SafetyException(L.T("この版では読めないフォルダー一覧です。"));
            if (data.Retention == null)
            {
                var existing = data.Folders.Count != 0 || data.Removed.Count != 0 || File.Exists(old);
                SetRetention(new RetentionSettings(existing ? null : 90));
            }
            else data.Retention.Validate();
            RefreshProfiles();
            return;
        }
        var legacy = File.Exists(old);
        data = new CatalogData { Retention = new RetentionSettings(legacy ? null : 90) };
        // Version 0.1 kept one folder in settings.json. The old files stay, so going back still works.
        if (!legacy) return;
        PathSafety.EnsureNoLinks(old);
        var profile = JsonFiles.Read<BackupProfile>(old);
        data.Folders.Add(profile);
        var resident = Path.Combine(AppDirectory, "resident.json");
        var moved = ResumePath(profile.Id);
        if (File.Exists(resident) && !File.Exists(moved))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.Copy(resident, moved);
        }
        Save();
    }

    public string ResumePath(string id) => Path.Combine(AppDirectory, "profiles", id, "resident.json");

    /// <summary>Builds and checks a profile without saving it.</summary>
    public BackupProfile Propose(string source, string destination, FileFilter filter)
        => Propose(source, destination, filter, true);

    private BackupProfile Propose(string source, string destination, FileFilter filter, bool reuse)
    {
        source = PathSafety.Normalize(source);
        destination = PathSafety.Normalize(destination);
        var earlier = reuse ? data.Removed.FirstOrDefault(p => Same(PathSafety.Normalize(p.SourceDirectory), source)
            && Same(PathSafety.Normalize(p.BackupDirectory), destination)) : null;
        var id = earlier?.Id ?? Guid.NewGuid().ToString("N");
        var profile = earlier != null ? earlier with { Filter = filter } : new BackupProfile
        {
            Id = id, SourceDirectory = source, BackupDirectory = destination, Filter = filter,
            StateDirectory = Path.Combine(AppDirectory, "profiles", id, "state"),
            RecoveryDirectory = Path.Combine(AppDirectory, "profiles", id, "recovery")
        };
        ValidatePair(profile);
        return profile;
    }

    public void Add(BackupProfile profile)
    {
        ValidatePair(profile);
        data.Removed.RemoveAll(p => p.Id == profile.Id);
        data.Folders.Add(profile);
        Save();
    }

    public void Update(BackupProfile profile)
    {
        var index = data.Folders.FindIndex(p => p.Id == profile.Id);
        if (index < 0) throw new SafetyException(L.T("一覧にないフォルダーです。"));
        var current = data.Folders[index];
        if (current.SnapshotLocation != profile.SnapshotLocation
            || current.SourceDirectory != profile.SourceDirectory || current.BackupDirectory != profile.BackupDirectory
            || current.StateDirectory != profile.StateDirectory || current.RecoveryDirectory != profile.RecoveryDirectory)
            ValidatePair(profile, current);
        data.Folders[index] = profile;
        Save();
    }

    /// <summary>Takes a folder off the list. Copies, settings and recovery data are not deleted.</summary>
    public void Remove(string id, bool forget = false)
    {
        var profile = data.Folders.FirstOrDefault(p => p.Id == id);
        if (profile == null) return;
        EnsureCanRemove(id);
        data.Folders.Remove(profile);
        if (!forget) data.Removed.Add(profile);
        Save();
    }

    public void EnsureCanRemove(string id)
    {
        var profile = data.Folders.FirstOrDefault(p => p.Id == id);
        if (profile != null && BackupEngine.SavedRestore(profile))
            throw new SafetyException(L.T("復元を終了してから一覧から外してください。"));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void SetRetention(RetentionSettings settings)
    {
        settings.Validate();
        var updated = data with { Retention = settings };
        Save(updated);
        data = updated;
    }

    private void Save(CatalogData? updated = null)
    {
        Directory.CreateDirectory(AppDirectory);
        PathSafety.EnsureSingleLinkForWrite(path);
        JsonFiles.Write(path, updated ?? data);
        RefreshProfiles();
    }
}

public enum FolderHealth { NotReady, Copying, UpToDate, Paused, Restoring, NeedsAttention }

/// <summary>One folder at run time: its engine, its watcher and what the user should be told.</summary>
public sealed partial class FolderSession : IAsyncDisposable
{
    private readonly FolderCatalog catalog;
    private BackupEngine? engine;
    private BackupWorker? worker;
    private volatile CopyProgress? progress;

    public BackupProfile Profile { get; private set; }
    public string? LoadError { get; private set; }
    public BackupEngine Engine => engine ?? throw new SafetyException(LoadError ?? L.T("このフォルダーは開けません。"));
    public BackupStatus? Status => engine?.Status;
    public IReadOnlyList<PendingFile> PendingFiles => Status?.PendingFiles ?? [];
    public MassChangeHold? MassChange => Status?.MassChange;
    public int PendingCount => PendingFiles.Count;
    public DateTimeOffset? LastSuccessfulScanUtc => Status?.LastSuccessfulScanUtc;
    public CopyProgress? Progress => progress;
    public bool IsRunning => worker?.IsRunning == true;
    public string Name => catalog.DisplayName(Profile);
    public string FolderName => FolderCatalog.FolderName(Profile);
    public event Action? Changed;
    public event Action<string>? Message;

    public FolderSession(FolderCatalog catalog, BackupProfile profile) : this(catalog, profile, true) { }

    internal FolderSession(FolderCatalog catalog, BackupProfile profile, bool maintenance)
    {
        this.catalog = catalog;
        Profile = profile;
        Open(maintenance);
    }

    private Task startupRetention = Task.CompletedTask;

    private void Open(bool maintenance = true)
    {
        try
        {
            engine = new BackupEngine(Profile, catalog, maintenance) { ReadSensitivity = () => catalog.MassChangeSensitivity };
            if (maintenance) startupRetention = engine.CheckStartupRetentionAsync();
            worker = new BackupWorker(engine);
            engine.Message += Forward;
            engine.Progress += value => { progress = value; Changed?.Invoke(); };
            worker.Message += Forward;
            worker.StatusChanged += () => Changed?.Invoke();
            LoadError = null;
        }
        catch (Exception error) { engine = null; worker = null; LoadError = CopyError.Describe(error, location: CopyLocation.Local); }
    }

    private void Forward(string message) => Message?.Invoke($"{Name}: {message}");

    public FolderHealth Health
    {
        get
        {
            if (engine == null) return FolderHealth.NeedsAttention;
            var status = engine.Status;
            if (progress != null) return FolderHealth.Copying;
            if (!status.Initialized) return FolderHealth.NotReady;
            if (status.Mode == BackupMode.NeedsReview || worker!.LastError != null) return FolderHealth.NeedsAttention;
            if (status.Mode == BackupMode.Restoring) return FolderHealth.Restoring;
            if (status.MassChange != null) return FolderHealth.NeedsAttention;
            if (!worker.IsRunning) return FolderHealth.Paused;
            if (NeedsAttention(status.PendingFiles)) return FolderHealth.NeedsAttention;
            // Not "up to date" until the first comparison since starting has finished.
            return worker.HasSynced ? FolderHealth.UpToDate : FolderHealth.Copying;
        }
    }

    private bool NeedsAttention(IReadOnlyList<PendingFile> files)
    {
        var now = DateTimeOffset.UtcNow;
        var warning = catalog.InUseWarning;
        return files.Any(file => file.NeedsAttention(warning, now));
    }

    public static string WaitingText(int count) => L.F($"最新です ・ 使用中の{count}件は閉じたあとコピーします");

    public string? Problem => LoadError ?? (engine?.Status.Mode == BackupMode.NeedsReview
        ? L.T("コピー先がほかで変更されたため、上書きを止めています。")
        : MassChange?.Problem ?? worker?.LastError ?? (NeedsAttention(PendingFiles) ? L.F($"{PendingCount} 件のファイルのコピーを保留しています。") : null));

    public async Task ApproveMassChange(CancellationToken token = default)
    {
        await Engine.ApproveMassChange(token);
        Changed?.Invoke();
    }

    public Task<IntegrityReport> VerifyIntegrityAsync(IProgress<CopyProgress>? progress = null, CancellationToken token = default) =>
        Engine.VerifyIntegrityAsync(progress, token);

    public async Task InitializeAndStartAsync()
    {
        if (!Engine.Status.Initialized) await Task.Run(() => Engine.InitializeAsync());
        await StartAsync();
    }

    public async Task StartAsync()
    {
        _ = Engine;
        await worker!.StartAsync();
        Remember(true);
        Changed?.Invoke();
    }

    public async Task PauseAsync()
    {
        _ = Engine;
        Remember(false);
        await worker!.StopAsync();
    }

    /// <summary>Stops copying for this run only; the next launch resumes as before.</summary>
    public async Task ShutdownAsync()
    {
        if (worker != null) await worker.StopAsync();
    }

    public async Task BeginRestoreAsync()
    {
        if (Engine.Status.Mode == BackupMode.Restoring) return;
        await ShutdownAsync();
        await EnterRestoreAsync();
    }

    private async Task EnterRestoreAsync(bool local = false)
    {
        await Task.Run(() => Engine.BeginRestoreAsync(local));
        Remember(false);
        Changed?.Invoke();
    }

    // A null plan means the user cancelled the preview. Keep any pre-existing restore hold.
    public async Task<RestoreReceipt?> ApplyPreparedAsync(Func<Task<RestorePlan?>> prepare, bool requireStopped = false)
    {
        var running = IsRunning;
        if (Engine.Status.Mode != BackupMode.Restoring) await ShutdownAsync();
        var before = Engine.Status;
        // A scan may have entered review while we waited for it to stop.
        if (requireStopped && (before.Mode != BackupMode.Stopped || MassChange != null))
            throw new SafetyException(Problem ?? L.T("アプリで状態を確認してください。"));
        var entered = before.Mode != BackupMode.Restoring;
        var resume = entered && ShouldResume();
        RestoreReceipt? receipt = null;
        try
        {
            if (entered) await EnterRestoreAsync(local: true);
            var plan = await prepare();
            if (plan != null) receipt = await Task.Run(() => Engine.ApplyRestoreAsync(plan));
            return receipt;
        }
        finally
        {
            if (entered && receipt == null && await Engine.CancelUnwrittenRestoreAsync(before))
            {
                // Preserve the next launch's intent even if the drive is now unavailable.
                if (resume) Remember(true);
                if (running && before.Mode == BackupMode.Stopped && before.MassChange == null)
                    await worker!.StartAsync();
                Changed?.Invoke();
            }
        }
    }

    public bool ShouldResume() => engine != null
        && ResidentPreferences.ShouldResume(catalog.ResumePath(Profile.Id), Profile.Id, engine.Status);

    internal void Remember(bool resume)
    {
        var path = catalog.ResumePath(Profile.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ResidentPreferences.Save(path, Profile.Id, resume);
    }

    public async Task ChangeFilterAsync(FileFilter filter)
    {
        var resume = IsRunning;
        await CloseAsync();
        Profile = Profile with { Filter = filter };
        catalog.Update(Profile);
        Open();
        if (resume) await StartAsync();
        Changed?.Invoke();
    }

    private async Task CloseAsync()
    {
        if (worker != null) await worker.DisposeAsync();
        await startupRetention;
        engine?.Dispose();
        worker = null;
        engine = null;
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
