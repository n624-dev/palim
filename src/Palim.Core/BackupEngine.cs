using System.Text.Json;

namespace Palim.Core;

public sealed partial class BackupEngine : IDisposable
{
    private readonly BackupProfile profile;
    private readonly FileStream processLock;
    private readonly SemaphoreSlim gate = new(1);
    private readonly string statePath;
    private BackupState state;
    private BackupStatus status = new(false, BackupMode.Stopped, 0, 0, null, null);
    public BackupProfile Profile => profile;
    public BackupStatus Status => Volatile.Read(ref status);
    public IReadOnlyList<PendingFile> PendingFiles => Status.PendingFiles;
    public int PendingCount => Status.PendingCount;
    public DateTimeOffset? LastSuccessfulScanUtc => Status.LastSuccessfulScanUtc;
    public event Action<string>? Message;
    public event Action<CopyProgress?>? Progress;

    public BackupEngine(BackupProfile profile) : this(profile, null) { }

    internal BackupEngine(BackupProfile profile, FolderCatalog? catalog, bool maintenance = true)
    {
        var offline = !Directory.Exists(profile.BackupDirectory);
        PathSafety.Validate(profile, offline);
        this.profile = profile;
        this.catalog = catalog;
        Directory.CreateDirectory(profile.StateDirectory);
        statePath = Path.Combine(profile.StateDirectory, "state.json");
        var lockPath = Path.Combine(profile.StateDirectory, "application.lock");
        PathSafety.EnsureSingleLinkForWrite(lockPath);
        processLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            PathSafety.EnsureSingleLinkForWrite(statePath);
            state = File.Exists(statePath) ? JsonFiles.Read<BackupState>(statePath) : new BackupState
            {
                ProfileId = profile.Id,
                SourceDirectory = PathSafety.Normalize(profile.SourceDirectory),
                BackupDirectory = PathSafety.Normalize(profile.BackupDirectory)
            };
            if (state.SchemaVersion != 1 || state.ProfileId != profile.Id || !Enum.IsDefined(state.Mode)
                || state.SourceDirectory != PathSafety.Normalize(profile.SourceDirectory)
                || state.BackupDirectory != PathSafety.Normalize(profile.BackupDirectory))
                throw new SafetyException(L.T("設定と管理記録が一致しません。既存の管理記録は上書きしません。"));
            state.Files = new Dictionary<string, FileRecord>(state.Files, StringComparer.OrdinalIgnoreCase);
            ReplayWrites();
            // Earlier states only recorded completed scans, all of which were successful.
            if (state.PendingFiles.Count == 0) state.LastSuccessfulScanUtc ??= state.LastScanUtc;
            var held = new PendingSet(state.PendingFiles, keepPrevious: true);
            var paths = state.Files.Keys.Union(state.PendingFiles.Select(f => f.RelativePath)
                .Concat(state.UnsettledWrites.Select(w => w.RelativePath)), StringComparer.OrdinalIgnoreCase);
            foreach (var relative in paths)
            {
                try { PathSafety.Resolve(profile.SourceDirectory, relative); }
                catch (Exception error) when (held.Record(relative, error)) { }
                catch (Exception error) { CopyError.At(error, relative, CopyLocation.Source); throw; }
                if (offline) continue;
                try { PathSafety.Resolve(profile.BackupDirectory, relative); }
                catch (Exception error) when (held.Record(relative, error)) { }
                catch (Exception error) { CopyError.At(error, relative, CopyLocation.Destination); throw; }
            }
            state.PendingFiles = held.Files;
            foreach (var record in state.Files.Values)
            {
                if (record.BackupHash != null && (record.BackupHash.Length != 64 || !record.BackupHash.All(Uri.IsHexDigit)))
                    throw new SafetyException(L.T("管理記録のハッシュが不正です。"));
            }
            foreach (var relative in state.Directories) PathSafety.Resolve(profile.SourceDirectory, relative);
            // Launching the application must not restart a previously running backup.
            var running = state.Mode == BackupMode.Running;
            if (running) state.Mode = BackupMode.Stopped;
            if (maintenance && (running || unsavedWrites)) Save();
            UpdateStatus();
            RegisterSource();
        }
        catch { processLock.Dispose(); throw; }
    }

    public async Task<IReadOnlyList<FileChange>> PreviewAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ValidateRoots(state.Initialized);
            var held = new PendingSet(state.PendingFiles);
            var source = FileInventory.Read(profile.SourceDirectory, token, profile.Filter, held);
            var changes = new List<FileChange>();
            foreach (var file in source.Files.Values)
            {
                if (!TryDestinationHash(file.RelativePath, held, out var targetHash)) continue;
                state.Files.TryGetValue(file.RelativePath, out var record);
                var action = targetHash == file.Hash ? "一致"
                    : record == null && targetHash != null ? "初回競合（上書き禁止）"
                    : record != null && targetHash != record.BackupHash ? "コピー先変更（要確認）"
                    : targetHash == null ? "新規コピー" : "更新";
                changes.Add(new FileChange(file.RelativePath, action, file.Hash, targetHash));
            }
            foreach (var (relative, record) in state.Files)
                if (!source.Files.ContainsKey(relative) && !held.Contains(relative) && TryDestinationHash(relative, held, out _))
                    changes.Add(new FileChange(relative, source.Scan.IsExcluded(relative, record.Length) ? "対象外・バックアップ保持" : "削除済み・バックアップ保持", null, record.BackupHash));
            AddPendingChanges(changes, held);
            return changes;
        }
        finally { gate.Release(); }
    }

    // Flush an intent before each rename without rewriting the entire growing state per file.
    private sealed record InitialWrite(string Relative, string Hash, string Stage, string? FileId, string? PreviousHash);

    private string InitialJournal(Guid id) => Path.Combine(profile.StateDirectory, $"initial-{id:N}.jsonl");

    private Dictionary<string, InitialWrite> ReadInitialWrites()
    {
        var writes = new Dictionary<string, InitialWrite>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in state.InitialJournals)
        {
            var path = InitialJournal(id);
            PathSafety.EnsureSingleLinkForWrite(path);
            var header = JsonSerializer.Serialize(id);
            foreach (var line in File.ReadLines(path))
            {
                if (line == header) continue;
                try
                {
                    if (JsonSerializer.Deserialize<InitialWrite>(line, JournalOptions) is { } write
                        && FolderCatalog.IsTakeoverStage(write.Stage))
                        writes[write.Relative] = write;
                }
                catch (JsonException) { } // A torn final intent could not have published.
            }
        }
        return writes;
    }

    // Only retire tracked journals after the completed state is durable. Older
    // journals without an ownership header are left alone.
    private static void RemoveJournal(string path, Guid id)
    {
        try
        {
            PathSafety.EnsureSingleLinkForWrite(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            using var reader = new StreamReader(file);
            if (reader.ReadLine() == JsonSerializer.Serialize(id) && PathSafety.StillAtPath(file))
                File.Delete(path);
        }
        catch (Exception error) when (IsReadError(error)) { }
    }

    private bool Published(Dictionary<string, InitialWrite> writes, string relative, string hash)
    {
        if (!writes.TryGetValue(relative, out var write) || (write.Hash != hash && write.PreviousHash != hash)) return false;
        // A failed no-overwrite rename leaves the stage in place.
        var stage = Path.Combine(profile.BackupDirectory, write.Stage);
        PathSafety.EnsureNoLinks(stage);
        if (Path.Exists(stage)) return false;
        if (write.FileId == null) return true;
        using var input = FileInventory.OpenStable(PathSafety.Resolve(profile.BackupDirectory, relative));
        return FileStamp.Read(input).FileId == write.FileId;
    }

    public async Task<string> InitializeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            using var lease = await LockSourceAsync(token);
            if (state.Initialized) throw new SafetyException(L.T("初回コピーは完了しています。"));
            ValidateRoots(false);
            Progress?.Invoke(new CopyProgress(0, 0, null));
            var held = new PendingSet(state.PendingFiles);
            var inventory = FileInventory.Read(profile.SourceDirectory, token, profile.Filter, held);
            var initialIdentity = PathSafety.DirectoryIdentity(profile.SourceDirectory);
            var marker = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
            var resume = File.Exists(marker) && initialIdentity == state.SourceIdentity
                && PathSafety.DirectoryIdentity(profile.BackupDirectory) == state.BackupIdentity;
            var published = resume ? ReadInitialWrites() : new Dictionary<string, InitialWrite>();
            // Check every existing destination BEFORE creating a checkpoint or modifying destination files.
            foreach (var file in inventory.Files.Values)
            {
                if (!TryDestinationHash(file.RelativePath, held, out var existing)) continue;
                if (existing != null && existing != file.Hash && !Published(published, file.RelativePath, existing))
                    throw new SafetyException(L.F($"コピー先に異なる内容があります。上書きしません: {file.RelativePath}"));
            }
            PathSafety.EnsureSingleLinkForWrite(marker);
            if (File.Exists(marker))
            {
                var owner = JsonFiles.Read<BackupOwner>(marker);
                if (owner.ProfileId != profile.Id || owner.SourceIdentity != initialIdentity
                    || owner.BackupIdentity != PathSafety.DirectoryIdentity(profile.BackupDirectory))
                    throw new SafetyException(L.T("コピー先は別のバックアップに使用されています。"));
            }

            EnsureJournal(token);
            var checkpoint = NewRecoveryFolder("initial-source");
            var snapshot = new List<SnapshotFile>();
            foreach (var relative in inventory.Directories)
                Directory.CreateDirectory(PathSafety.Resolve(checkpoint, relative));
            foreach (var file in inventory.Files.Values)
            {
                token.ThrowIfCancellationRequested();
                if (FileInventory.TryCapture(profile.SourceDirectory, file.RelativePath, checkpoint, file.Hash, held) is { } captured)
                    snapshot.Add(captured);
            }
            JsonFiles.Write(Path.Combine(checkpoint, ".msys-backup-snapshot.json"), snapshot);
            if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != initialIdentity)
                throw new SafetyException(L.T("作業元が入れ替わりました。コピーを中止しました。"));
            Directory.CreateDirectory(profile.BackupDirectory);
            PathSafety.Validate(profile);
            var obsolete = resume ? [] : state.InitialJournals;
            if (!resume) state.InitialJournals = [];
            state.Files.Clear();
            state.SourceIdentity = initialIdentity;
            state.BackupIdentity = PathSafety.DirectoryIdentity(profile.BackupDirectory);
            if (!File.Exists(marker))
            {
                var temporary = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, new BackupOwner(profile.Id, initialIdentity, state.BackupIdentity), JsonFiles.Options);
                    output.Flush(true);
                }
                File.Move(temporary, marker);
            }
            CreateBackupDirectories(inventory, held);
            var id = Guid.NewGuid();
            using var journal = new FileStream(InitialJournal(id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(journal, id, JournalOptions);
            journal.WriteByte((byte)'\n');
            journal.Flush(true);
            state.InitialJournals.Add(id);
            Save();
            foreach (var abandoned in obsolete) RemoveJournal(InitialJournal(abandoned), abandoned);
            foreach (var file in snapshot)
            {
                token.ThrowIfCancellationRequested();
                Progress?.Invoke(new CopyProgress(state.Files.Count, snapshot.Count, file.RelativePath));
                if (held.Contains(file.RelativePath) || !TryDestinationHash(file.RelativePath, held, out var existing)) continue;
                if (existing != null && existing != file.Hash && !Published(published, file.RelativePath, existing))
                    throw new SafetyException(L.F($"コピー先に異なる内容があります。上書きしません: {file.RelativePath}"));
                if (existing != file.Hash)
                {
                    Action Remember(string stage, string? fileId)
                    {
                        var start = journal.Position;
                        JsonSerializer.Serialize(journal, new InitialWrite(file.RelativePath, file.Hash, stage, fileId, existing), JournalOptions);
                        journal.WriteByte((byte)'\n');
                        journal.Flush(true);
                        return () =>
                        {
                            journal.SetLength(start);
                            journal.Flush(true);
                        };
                    }
                    if (existing != null)
                    {
                        var prior = published[file.RelativePath];
                        Remember(prior.Stage, prior.FileId);
                    }
                    if (!WriteVerified(PathSafety.Resolve(checkpoint, file.RelativePath), profile.BackupDirectory,
                        existing, file.Hash, "backup-before-update", file.RelativePath, out _, held, beforePublish: Remember)) continue;
                }
                RecordScan(file.RelativePath, HistoryKind.Added, file.Hash, file.Length,
                    PathSafety.Resolve(checkpoint, file.RelativePath), file.Hash);
                state.Files[file.RelativePath] = new FileRecord
                {
                    BackupHash = file.Hash, Length = file.Length, LastCopiedUtc = DateTimeOffset.UtcNow
                };
            }
            journal.Dispose();
            state.Directories = inventory.Directories.ToList();
            var completedJournals = state.InitialJournals;
            state.InitialJournals = [];
            state.Initialized = true;
            state.Mode = BackupMode.Stopped;
            state.Notice = L.F($"初回のローカル退避: {checkpoint}。クラウドに同期する場合は、同期の状態も確認してください。");
            FinishScan(held);
            foreach (var completed in completedJournals) RemoveJournal(InitialJournal(completed), completed);
            Log(state.PendingFiles.Count == 0 ? L.T("初回退避とコピーを完了しました。自動コピーは停止中です。") : state.Notice!);
            return checkpoint;
        }
        finally { Progress?.Invoke(null); gate.Release(); }
    }

    public async Task ResumeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ValidateRoots(true);
            if (state.Mode == BackupMode.Restoring)
                throw new SafetyException(L.T("復元モードです。「復元を完了して停止状態に戻す」を先に実行してください。"));
            if (state.Mode == BackupMode.NeedsReview)
                throw new SafetyException(L.T("コピー先が変更されています。復元または退避付き再同期で確認してください。"));
            if (state.MassChange != null) throw new SafetyException(state.MassChange.Problem);
            // Resume only checks destinations. Keep existing holds until a complete scan.
            var held = new PendingSet(state.PendingFiles, keepPrevious: true);
            ValidateDestination(held: held);
            state.PendingFiles = held.Files;
            lastFullScanUtc = null;
            state.Mode = BackupMode.Running;
            state.Notice = null;
            Save();
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (state.Mode == BackupMode.Running) { state.Mode = BackupMode.Stopped; Save(); }
        }
        finally { gate.Release(); }
    }

    private async Task<ScanResult> SyncCoreAsync(bool force, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            using var lease = await LockSourceAsync(token);
            if (state.Mode != BackupMode.Running) throw new SafetyException(L.T("自動コピーは開始されていません。"));
            ValidateRoots(true);
            CheckRetention(token);
            Progress?.Invoke(new CopyProgress(0, 0, null));
            var held = new PendingSet(state.PendingFiles);
            var full = BeginScan(force);
            var hashes = new ScanHashes(state.Files);
            var inventory = FileInventory.Read(profile.SourceDirectory, token, profile.Filter, held, hashes);
            ValidateDestination(held: held, useCache: true);
            // Unmanaged collisions must be checked before any update in this scan.
            foreach (var file in inventory.Files.Values)
                if (!state.Files.ContainsKey(file.RelativePath))
                    CheckNewDestination(file, held);
            CheckMassChanges(inventory, held);
            EnsureJournal(token);
            RetryHistory(token);
            RetryImports(token);
            var changes = new List<FileChange>();
            var copied = 0;
            var pending = inventory.Files.Values.Count(f => !held.Contains(f.RelativePath)
                && (!state.Files.TryGetValue(f.RelativePath, out var known) || known.BackupHash != f.Hash));
            CreateBackupDirectories(inventory, held);
            foreach (var file in inventory.Files.Values)
            {
                token.ThrowIfCancellationRequested();
                if (held.Contains(file.RelativePath)) continue;
                state.Files.TryGetValue(file.RelativePath, out var record);
                var existing = record == null ? CheckNewDestination(file, held) : record.BackupHash;
                if (held.Contains(file.RelativePath)) continue;
                if (file.Hash != existing)
                {
                    Progress?.Invoke(new CopyProgress(copied, pending, file.RelativePath));
                    var stage = NewRecoveryFolder("copy-stage", file.RelativePath);
                    record = new FileRecord { BackupHash = file.Hash, Length = file.Length };
                    if (FileInventory.TryCapture(profile.SourceDirectory, file.RelativePath, stage, file.Hash, held) == null)
                    {
                        RemoveCopyStage(stage, file.RelativePath, null, profile.SourceDirectory);
                        continue;
                    }
                    if (!WriteVerified(PathSafety.Resolve(stage, file.RelativePath), profile.BackupDirectory,
                            existing, file.Hash, "backup-before-update", file.RelativePath, out _, held, record,
                            beforeWrite: previous => BeginWrite(NewEntry(file.RelativePath,
                                existing == null ? HistoryKind.Added : HistoryKind.Updated, file.Hash, file.Length, previous, existing))))
                    {
                        CancelWrite();
                        RemoveCopyStage(stage, file.RelativePath, file.Hash, profile.SourceDirectory);
                        continue;
                    }
                    copied++;
                    changes.Add(new FileChange(file.RelativePath, existing == null ? "新規コピー" : "更新", file.Hash, existing));
                    record.LastCopiedUtc = DateTimeOffset.UtcNow;
                    hashes.ConfirmSource(file.RelativePath, record);
                    CompleteWrite(record);
                    RemoveCopyStage(stage, file.RelativePath, file.Hash, profile.BackupDirectory);
                    continue;
                }
                if (record == null || record.DeletedFromSourceUtc != null)
                {
                    state.PendingHistory.Add(NewEntry(file.RelativePath, HistoryKind.Added, file.Hash, file.Length, null, null));
                    state.Files[file.RelativePath] = new FileRecord { BackupHash = file.Hash, Length = file.Length, LastCopiedUtc = DateTimeOffset.UtcNow };
                }
                hashes.ConfirmSource(file.RelativePath, state.Files[file.RelativePath]);
            }
            foreach (var (relative, record) in state.Files)
                if (!inventory.Files.ContainsKey(relative) && !held.Contains(relative))
                {
                    record.SourceStamp = null;
                    if (inventory.Scan.IsExcluded(relative, record.Length)) // Excluded is not deleted.
                    {
                        record.DeletedFromSourceUtc = null;
                        continue;
                    }
                    if (record.DeletedFromSourceUtc == null)
                    {
                        state.PendingHistory.Add(NewEntry(relative, HistoryKind.DeletedAtSource, record.BackupHash, record.Length, null, null));
                        record.DeletedFromSourceUtc = DateTimeOffset.UtcNow;
                    }
                    changes.Add(new FileChange(relative, "削除済み・バックアップ保持", null, record.BackupHash));
                }
            state.Directories = inventory.Directories.ToList();
            AddPendingChanges(changes, held);
            state.LastScanUtc = DateTimeOffset.UtcNow;
            state.Notice = L.T("ローカルコピーの照合完了。クラウドに同期する場合は、同期の状態も確認してください。");
            CloseWrites();
            FinishScan(held); // Commit the records and their history rows together.
            FlushHistory();
            if (full) lastFullScanUtc = state.LastScanUtc;
            Log(state.PendingFiles.Count > 0 ? state.Notice! : L.F($"照合完了: コピー {copied} 件、削除済み保持 {state.Files.Values.Count(f => f.DeletedFromSourceUtc != null)} 件。"));
            return new ScanResult(changes, copied, state.Files.Values.Count(f => f.DeletedFromSourceUtc != null), state.LastScanUtc.Value);
        }
        catch { AbandonWrites(); throw; }
        finally { Progress?.Invoke(null); gate.Release(); }
    }

    public Task BeginRestoreAsync(CancellationToken token = default) => BeginRestoreAsync(false, token);

    internal async Task BeginRestoreAsync(bool local, CancellationToken token = default)
    {
        await gate.WaitAsync(token); // Wait for any current write to finish before acknowledging pause.
        try
        {
            using var lease = await LockSourceAsync(token, copying: false);
            if (!state.Initialized) throw new SafetyException(L.T("初回バックアップが未完了です。"));
            ValidateRoots(true, local);
            state.Mode = BackupMode.Restoring;
            state.Notice = L.T("復元モード。再起動しても自動コピーは再開しません。");
            Save();
            Log(L.T("復元モードに入りました。"));
        }
        finally { gate.Release(); }
    }

    public Task<RestorePlan> PrepareRestoreAsync(IEnumerable<string> relativePaths, string? inputDirectory = null, CancellationToken token = default)
        => PrepareAsync(relativePaths, inputDirectory, null, token);

    private async Task<RestorePlan> PrepareAsync(IEnumerable<string>? relativePaths, string? inputDirectory,
        string? expectedHash, CancellationToken token, string? snapshotId = null)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            var local = snapshotId != null || expectedHash != null;
            ValidateRoots(true, local);
            var store = snapshotId == null ? null : OpenSnapshots();
            var files = store?.Read(snapshotId!).Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            var input = store?.Blobs ?? PathSafety.Normalize(inputDirectory ?? profile.BackupDirectory);
            PathSafety.EnsureNoLinks(input);
            if (PathSafety.Within(input, profile.SourceDirectory) || PathSafety.Within(profile.SourceDirectory, input))
                throw new SafetyException(L.T("復元元に作業用フォルダーは指定できません。"));
            var paths = (relativePaths ?? files!.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0) throw new SafetyException(L.T("復元対象を選択してください。"));
            var id = Guid.NewGuid().ToString("N");
            var stage = NewRecoveryFolder("restore-stage-" + id);
            var items = new List<RestoreItem>();
            foreach (var relative in paths)
            {
                token.ThrowIfCancellationRequested();
                var original = PathSafety.Resolve(profile.SourceDirectory, relative);
                PathSafety.EnsureSingleLinkForWrite(original);
                var originalHash = FileInventory.HashIfExists(original);
                var blob = files == null ? null : files.GetValueOrDefault(relative)?.Hash
                    ?? throw SnapshotStore.Invalid();
                var snapshot = FileInventory.TryCapture(input, relative, stage, blob ?? expectedHash, null, blob)!;
                items.Add(new RestoreItem(relative, snapshot.Hash, originalHash));
            }
            var plan = new RestorePlan(id, input, stage, items) { Local = local };
            JsonFiles.Write(Path.Combine(stage, ".msys-backup-restore-plan.json"), plan);
            Log(L.F($"復元プレビューを作成しました: {items.Count} 件。作業元は変更していません。"));
            return plan;
        }
        finally { gate.Release(); }
    }

    public async Task<RestoreReceipt> ApplyRestoreAsync(RestorePlan plan, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            ValidateRoots(true, plan.Local);
            if (!Guid.TryParseExact(plan.Id, "N", out _) || !PathSafety.Within(plan.StageDirectory, profile.RecoveryDirectory)
                || PathSafety.Normalize(plan.StageDirectory) == PathSafety.Normalize(profile.RecoveryDirectory))
                throw new SafetyException(L.T("復元プランの退避先が不正です。"));
            var savedPlan = JsonFiles.Read<RestorePlan>(Path.Combine(plan.StageDirectory, ".msys-backup-restore-plan.json"));
            if (JsonSerializer.Serialize(savedPlan, JsonFiles.Options) != JsonSerializer.Serialize(plan, JsonFiles.Options))
                throw new SafetyException(L.T("復元プランが変更されました。再確認してください。"));
            if (plan.Items.Count == 0 || plan.Items.Select(i => i.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Items.Count)
                throw new SafetyException(L.T("復元対象が空か重複しています。"));
            foreach (var item in plan.Items)
            {
                token.ThrowIfCancellationRequested();
                var target = PathSafety.Resolve(profile.SourceDirectory, item.RelativePath);
                PathSafety.EnsureSingleLinkForWrite(target);
                if (FileInventory.HashIfExists(target) != item.OriginalHash)
                    throw new SafetyException(L.F($"プレビュー後に作業元が変更されました。上書きしません: {item.RelativePath}"));
                if (FileInventory.HashIfExists(PathSafety.Resolve(plan.StageDirectory, item.RelativePath)) != item.StagedHash)
                    throw new SafetyException(L.F($"復元データが変更されました: {item.RelativePath}"));
            }
            EnsureJournal(token);
            var originals = NewRecoveryFolder("source-before-restore-" + plan.Id);
            // Capture ALL originals, and persist the receipt BEFORE overwriting even one source file.
            foreach (var item in plan.Items.Where(i => i.OriginalHash != null))
                FileInventory.Capture(profile.SourceDirectory, item.RelativePath, originals, item.OriginalHash);
            var receipt = new RestoreReceipt { Plan = plan, OriginalDirectory = originals };
            var receiptPath = Path.Combine(originals, ".msys-backup-restore-receipt.json");
            JsonFiles.Write(receiptPath, receipt);
            var pending = new PendingRestore(plan.Id, receiptPath, 0, plan.Items.Count);
            state.PendingRestores.Add(pending);
            var writeStarted = false;
            try
            {
                Save(); // A crash anywhere after this point requires explicit review.
                foreach (var item in plan.Items)
                {
                    token.ThrowIfCancellationRequested();
                    ValidateRoots(true, plan.Local);
                    var staged = PathSafety.Resolve(plan.StageDirectory, item.RelativePath);
                    var length = new FileInfo(staged).Length;
                    WriteVerified(staged,
                        profile.SourceDirectory, item.OriginalHash,
                        item.StagedHash, "source-write-rollback", item.RelativePath, out _, writing: () => writeStarted = true);
                    receipt.Applied.Add(item.RelativePath);
                    state.PendingRestores[^1] = pending = pending with { Applied = receipt.Applied.Count };
                    JsonFiles.Write(receiptPath, receipt);
                    Record(item.RelativePath, HistoryKind.Restored, item.StagedHash, length,
                        item.OriginalHash == null ? null : PathSafety.Resolve(originals, item.RelativePath), item.OriginalHash);
                    // Acknowledge only the exact destination version chosen for restoration.
                    if (state.Files.TryGetValue(item.RelativePath, out var record))
                    {
                        record.SourceStamp = record.DestinationStamp = null;
                        var destinationHash = plan.Local ? null : FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, item.RelativePath));
                        if (destinationHash == item.StagedHash)
                        {
                            record.BackupHash = destinationHash;
                            record.Length = length;
                        }
                        record.DeletedFromSourceUtc = null;
                    }
                    Save();
                }
                receipt.Completed = true;
                JsonFiles.Write(receiptPath, receipt);
                state.Notice = L.F($"復元前の内容を退避しています: {originals}。復元モードは継続中です。");
                Log(L.F($"復元を適用しました: {receipt.Applied.Count} 件。退避先: {originals}"));
                ClearPendingRestore(pending);
                return receipt;
            }
            catch (Exception error)
            {
                // Applied can still be zero after a partial overwrite. Only discard a
                // pending attempt when we know no source file could have changed.
                if (!writeStarted) ClearPendingRestore(pending);
                LogError(error);
                receipt.Error = CopyError.Describe(error, location: CopyLocation.Local);
                JsonFiles.Write(receiptPath, receipt);
                if (!writeStarted) throw;
                state.Notice = L.F($"復元が途中で停止しました。復元前のデータ: {originals}");
                Save();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    // Confirm exactly the attempt and progress shown to the user. A plan can be retried.
    public async Task ConfirmPartialRestoreAsync(PendingRestore reviewed, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            ClearPendingRestore(reviewed);
        }
        finally { gate.Release(); }
    }

    private void ClearPendingRestore(PendingRestore reviewed)
    {
        if (!state.PendingRestores.Remove(reviewed)) throw new SafetyException(L.T("復元の状態を再確認してください。"));
        try { Save(); }
        catch { state.PendingRestores.Add(reviewed); throw; }
    }

    private void RequireReviewedRestores()
    {
        if (state.PendingRestores.Count != 0)
            throw new SafetyException(L.T("途中で停止した復元の結果を確認してください。"));
    }

    internal async Task<bool> CancelUnwrittenRestoreAsync(BackupStatus before)
    {
        await gate.WaitAsync();
        try
        {
            if (state.Mode != BackupMode.Restoring || state.PendingRestores.Count != 0) return false;
            var notice = state.Notice;
            state.Mode = before.Mode;
            state.Notice = before.Notice;
            try { Save(); }
            catch
            {
                state.Mode = BackupMode.Restoring;
                state.Notice = notice;
                throw;
            }
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task CompleteRestoreAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            RequireReviewedRestores();
            // Finishing offline only stops copying. Resume revalidates the destination.
            var offline = !Directory.Exists(profile.BackupDirectory);
            ValidateRoots(true, offline);
            if (!offline)
            {
                ValidateDestination(false);
                if (state.MassChange is { } hold && hold.Paths.All(path => MatchesBackup(path, token)))
                    state.MassChange = null;
            }
            state.Mode = BackupMode.Stopped;
            state.Notice = L.T("復元モードを終了しました。自動コピーは停止中です。開始は別途操作してください。");
            Save();
        }
        finally { gate.Release(); }
    }

    // Explicit recovery when a destination was changed outside restore mode. Every divergent
    // version is preserved locally before allowing the source to become authoritative again.
    public async Task<string> PreserveDestinationAndReconcileAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireReviewedRestores();
            if (state.Mode == BackupMode.Running) throw new SafetyException(L.T("自動コピーを停止してください。"));
            ValidateRoots(true);
            EnsureJournal(token);
            SettleWrites(null);
            foreach (var entry in state.UnsettledWrites.ToArray()) KeepPreserved(entry);
            var recovery = NewRecoveryFolder("destination-before-reconcile");
            var updates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (relative, record) in state.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = PathSafety.Resolve(profile.BackupDirectory, relative);
                if (TypeConflict(path)) continue;
                var actual = FileInventory.HashIfExists(path);
                if (actual != record.BackupHash)
                {
                    if (actual != null) FileInventory.Capture(profile.BackupDirectory, relative, recovery, actual);
                    updates.Add(relative, actual);
                }
            }
            PreserveCollisions(recovery, updates, token);
            JsonFiles.Write(Path.Combine(recovery, ".msys-backup-reconcile.json"), updates);
            foreach (var (relative, hash) in updates)
            {
                var preserved = hash == null ? null : PathSafety.Resolve(recovery, relative);
                var length = preserved == null ? 0 : new FileInfo(preserved).Length;
                Record(relative, HistoryKind.Reconciled, hash, length, preserved, hash);
                state.Files.TryAdd(relative, new FileRecord());
                state.Files[relative].SourceStamp = state.Files[relative].DestinationStamp = null;
                state.Files[relative].BackupHash = hash;
                state.Files[relative].Length = length;
            }
            state.Mode = BackupMode.Stopped;
            state.Notice = L.F($"コピー先の変更を退避しました: {recovery}。次回開始時に パソコン側から更新します。");
            Save();
            return recovery;
        }
        finally { gate.Release(); }
    }

    private void ValidateRoots(bool requireInitialized, bool local = false)
    {
        PathSafety.Validate(profile, local);
        if (!Directory.Exists(profile.SourceDirectory)) throw new SafetyException(L.T("コピー元のフォルダーが見つかりません。移動や削除をしていないか確認してください。"));
        if (!requireInitialized) return;
        if (!state.Initialized) throw new SafetyException(L.T("初回退避とコピーを先に実行してください。"));
        if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != state.SourceIdentity)
            throw new SafetyException(L.T("作業元のフォルダーが入れ替わっています。自動処理を中止します。"));
        if (local) return;
        if (!Directory.Exists(profile.BackupDirectory))
            throw new SafetyException(L.T("コピー先が見つかりません。ドライブの接続を確認してください。"));
        if (PathSafety.DirectoryIdentity(profile.BackupDirectory) != state.BackupIdentity)
            throw new SafetyException(L.T("コピー先が消失・入れ替わっています。自動作成や上書きを行いません。"));
        var marker = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
        PathSafety.EnsureNoLinks(marker);
        var owner = JsonFiles.Read<BackupOwner>(marker);
        if (owner != new BackupOwner(profile.Id, state.SourceIdentity, state.BackupIdentity))
            throw new SafetyException(L.T("コピー先の所有情報が一致しません。"));
    }

    private static void AddPendingChanges(List<FileChange> changes, PendingSet held)
    {
        foreach (var file in held.Files)
            changes.Add(new FileChange(file.RelativePath, L.T("保留中"), null, null) { Pending = file });
    }

    private void FinishScan(PendingSet held)
    {
        state.PendingFiles = held.Files;
        if (state.PendingFiles.Count == 0) state.LastSuccessfulScanUtc = state.LastScanUtc ?? DateTimeOffset.UtcNow;
        else state.Notice = L.F($"{state.PendingFiles.Count} 件のファイルのコピーを保留しています。");
        Save();
    }

    private static bool TypeConflict(string path, bool directory = false)
    {
        if (!directory && Directory.Exists(path)) return true;
        for (var parent = directory ? path : Path.GetDirectoryName(path);
            parent != null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) return true;
        return false;
    }

    private void CreateBackupDirectories(FileInventory inventory, PendingSet held)
    {
        foreach (var relative in inventory.Directories)
        {
            try
            {
                var path = PathSafety.Resolve(profile.BackupDirectory, relative);
                if (TypeConflict(path, directory: true))
                    held.Add(relative, L.T("コピー先でファイルとフォルダーの名前が競合しています。"));
                else Directory.CreateDirectory(path);
            }
            catch (Exception error) { CopyError.At(error, relative, CopyLocation.Destination); throw; }
        }
    }

    private bool TryDestinationHash(string relative, PendingSet? held, out string? hash, FileRecord? cached = null)
    {
        try
        {
            var path = PathSafety.Resolve(profile.BackupDirectory, relative);
            if (held != null && TypeConflict(path))
            {
                held.Add(relative, L.T("コピー先でファイルとフォルダーの名前が競合しています。"));
                hash = null;
                return false;
            }
            hash = FileInventory.HashIfExists(path, cached);
            SettleWrite(relative, hash);
            return true;
        }
        catch (Exception error) when (held != null && held.Record(relative, error))
        {
            hash = null;
            return false;
        }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Destination); throw; }
    }

    private string? CheckNewDestination(SnapshotFile file, PendingSet held)
    {
        if (TryDestinationHash(file.RelativePath, held, out var hash) && hash != null && hash != file.Hash)
            Review(L.F($"新しいファイルのコピー先に異なる内容があります: {file.RelativePath}"));
        return hash;
    }

    private void ValidateDestination(bool enterReview = true, PendingSet? held = null, bool useCache = false)
    {
        SettleWrites(held);
        foreach (var (relative, record) in state.Files)
            if (TryDestinationHash(relative, held, out var hash, useCache ? record : null) && hash != record.BackupHash)
            {
                var message = L.F($"コピー先が変更・削除されています。上書きしません: {relative}");
                if (enterReview) Review(message);
                throw new DestinationChangedException(message);
            }
    }

    private void Review(string message)
    {
        state.Mode = BackupMode.NeedsReview;
        state.Notice = message;
        Save();
        throw new SafetyException(message);
    }

    private void RequireRestoreMode()
    {
        if (state.Mode != BackupMode.Restoring) throw new SafetyException(L.T("復元モードを開始してください。"));
    }

    private string NewRecoveryFolder(string purpose, string? relative = null)
    {
        try
        {
            PathSafety.EnsureNoLinks(profile.RecoveryDirectory);
            var folder = Path.Combine(profile.RecoveryDirectory, purpose + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch (Exception error) { CopyError.At(error, relative ?? L.T("このPC"), CopyLocation.Local); throw; }
    }

    private bool WriteVerified(string stagedFile, string destinationRoot, string? expectedHash, string newHash,
        string purpose, string relative, out string? previous, PendingSet? held = null, FileRecord? copied = null,
        Func<string, string?, Action>? beforePublish = null, Action? writing = null, Action<string?>? beforeWrite = null)
    {
        try
        {
            using var input = FileInventory.OpenStable(stagedFile);
            return WriteVerified(input, destinationRoot, expectedHash, newHash, purpose, relative, out previous, held, copied, beforePublish, writing, beforeWrite);
        }
        catch (Exception error) { CopyError.At(error, relative, destinationRoot == profile.BackupDirectory ? CopyLocation.Destination : CopyLocation.Source); throw; }
    }

    internal bool WriteVerified(Stream input, string destinationRoot, string? expectedHash, string newHash,
        string purpose, string relative, out string? previous, PendingSet? held = null, FileRecord? copied = null,
        Func<string, string?, Action>? beforePublish = null, Action? writing = null, Action<string?>? beforeWrite = null)
    {
        if (FileInventory.Hash(input) != newHash) throw new SafetyException(L.T("コピー元の退避データが一致しません。"));
        previous = null;
        FileStream? stream = null;
        var existed = expectedHash != null;
        try
        {
            var destination = PathSafety.Resolve(destinationRoot, relative);
            if (held == null) Directory.CreateDirectory(Path.GetDirectoryName(destination)!); // Restore may recreate missing folders.
            PathSafety.EnsureSingleLinkForWrite(destination);
            if (File.Exists(destination) != existed) throw new SafetyException(L.F($"確認後にコピー先が変わりました: {relative}"));
            if (existed) stream = new FileStream(destination, FileMode.Open,
                FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.WriteThrough);
        }
        catch (Exception error) when (held != null && held.Record(relative, error)) { return false; }
        if (stream == null)
        {
            beforeWrite?.Invoke(null); // Not a problem with this file, so never hold it.
            try { FolderCatalog.PublishMissing(input, destinationRoot, relative, newHash, beforePublish); }
            catch (Exception error) when (held != null && held.Record(relative, error)) { return false; }
            writing?.Invoke();
            return true;
        }
        using var output = stream;
        var actual = FileInventory.Hash(output);
        if (actual != expectedHash) throw new SafetyException(L.F($"確認後にコピー先が変更されました。上書きしません: {relative}"));
        try
        {
            previous = PathSafety.Resolve(NewRecoveryFolder(purpose, relative), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
            using var rollback = new FileStream(previous, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            output.CopyTo(rollback);
            rollback.Flush(true);
            if (FileInventory.Hash(rollback) != expectedHash) throw new SafetyException(L.T("上書き前の退避データが一致しません。"));
            output.Position = 0;
        }
        catch (Exception error) { CopyError.At(error, relative, CopyLocation.Local); throw; }
        beforeWrite?.Invoke(previous);
        try
        {
            writing?.Invoke();
            input.CopyTo(output);
            output.SetLength(input.Length);
            output.Flush(true);
            var stamp = FileStamp.Read(output);
            if (FileInventory.Hash(output) != newHash) throw new SafetyException(L.T("コピー後の照合に失敗しました。"));
            if (copied != null) copied.DestinationStamp = stamp.Settled();
        }
        catch
        {
            using var rollback = FileInventory.OpenStable(previous);
            output.Position = 0;
            rollback.CopyTo(output);
            output.SetLength(rollback.Length);
            output.Flush(true);
            throw;
        }
        return true;
    }

    private void Save()
    {
        // Outside a scan, everything in the journal is already part of the state. Retire it.
        var journal = state.SyncJournal;
        var retire = unsavedWrites && writes == null;
        if (retire || journal == null) state.SyncJournal = Guid.NewGuid();
        try
        {
            PathSafety.EnsureSingleLinkForWrite(statePath);
            JsonFiles.Write(statePath, state);
        }
        catch (Exception error)
        {
            state.SyncJournal = journal;
            CopyError.At(error, L.T("このPC"), CopyLocation.Local);
            throw;
        }
        if (retire)
        {
            unsavedWrites = false;
            if (journal is { } id) RemoveJournal(WriteJournal(id), id);
        }
        UpdateStatus();
    }

    private void UpdateStatus() => Volatile.Write(ref status, new BackupStatus(state.Initialized, state.Mode,
        state.Files.Count, state.Files.Values.Count(f => f.DeletedFromSourceUtc != null), state.LastScanUtc, state.Notice)
    {
        PendingRestores = state.PendingRestores.ToArray(),
        MassChange = state.MassChange,
        PendingFiles = state.PendingFiles.AsReadOnly(),
        LastSuccessfulScanUtc = state.LastSuccessfulScanUtc
    });

    internal void LogError(Exception error)
    {
        // Reporting a failed scan must not stop retries if the log drive is full too.
        try { AppendLog(error.Message); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private void AppendLog(string message)
    {
        var log = Path.Combine(profile.StateDirectory, "activity.log");
        PathSafety.EnsureSingleLinkForWrite(log);
        File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private void Log(string message)
    {
        try { AppendLog(message); }
        catch (Exception error) { CopyError.At(error, L.T("このPC"), CopyLocation.Local); throw; }
        Message?.Invoke(message);
    }

    public void Dispose()
    {
        lock (openEngines) openEngines.Remove(this);
        writes?.Dispose();
        processLock.Dispose();
        gate.Dispose();
    }
}
