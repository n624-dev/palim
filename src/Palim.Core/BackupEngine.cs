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
    public event Action<string>? Message;
    public event Action<CopyProgress?>? Progress;

    public BackupEngine(BackupProfile profile)
    {
        PathSafety.Validate(profile);
        this.profile = profile;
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
            foreach (var (relative, record) in state.Files)
            {
                PathSafety.Resolve(profile.SourceDirectory, relative);
                PathSafety.Resolve(profile.BackupDirectory, relative);
                if (record.BackupHash != null && (record.BackupHash.Length != 64 || !record.BackupHash.All(Uri.IsHexDigit)))
                    throw new SafetyException(L.T("管理記録のハッシュが不正です。"));
            }
            foreach (var relative in state.Directories) PathSafety.Resolve(profile.SourceDirectory, relative);
            // Launching the application must not restart a previously running backup.
            if (state.Mode == BackupMode.Running) { state.Mode = BackupMode.Stopped; Save(); }
            UpdateStatus();
            PurgeCopyStages();
        }
        catch { processLock.Dispose(); throw; }
    }

    public async Task<IReadOnlyList<FileChange>> PreviewAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ValidateRoots(state.Initialized);
            var source = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
            var changes = new List<FileChange>();
            foreach (var file in source.Files.Values)
            {
                var targetHash = FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, file.RelativePath));
                state.Files.TryGetValue(file.RelativePath, out var record);
                var action = targetHash == file.Hash ? "一致"
                    : record == null && targetHash != null ? "初回競合（上書き禁止）"
                    : record != null && targetHash != record.BackupHash ? "コピー先変更（要確認）"
                    : targetHash == null ? "新規コピー" : "更新";
                changes.Add(new FileChange(file.RelativePath, action, file.Hash, targetHash));
            }
            foreach (var (relative, record) in state.Files)
                if (!source.Files.ContainsKey(relative))
                    changes.Add(new FileChange(relative, profile.Filter.Includes(relative) ? "削除済み・バックアップ保持" : "対象外・バックアップ保持", null, record.BackupHash));
            return changes;
        }
        finally { gate.Release(); }
    }

    public async Task<string> InitializeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (state.Initialized) throw new SafetyException(L.T("初回コピーは完了しています。"));
            ValidateRoots(false);
            Progress?.Invoke(new CopyProgress(0, 0, null));
            var inventory = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
            var initialIdentity = PathSafety.DirectoryIdentity(profile.SourceDirectory);
            // Check every existing destination BEFORE creating a checkpoint or modifying destination files.
            foreach (var file in inventory.Files.Values)
            {
                var existing = FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, file.RelativePath));
                if (existing != null && existing != file.Hash)
                    throw new SafetyException(L.F($"コピー先に異なる内容があります。上書きしません: {file.RelativePath}"));
            }
            var marker = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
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
                snapshot.Add(FileInventory.Capture(profile.SourceDirectory, file.RelativePath, checkpoint, file.Hash));
            }
            JsonFiles.Write(Path.Combine(checkpoint, ".msys-backup-snapshot.json"), snapshot);
            if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != initialIdentity)
                throw new SafetyException(L.T("作業元が入れ替わりました。コピーを中止しました。"));
            Directory.CreateDirectory(profile.BackupDirectory);
            PathSafety.Validate(profile);
            state.SourceIdentity = initialIdentity;
            state.BackupIdentity = PathSafety.DirectoryIdentity(profile.BackupDirectory);
            if (!File.Exists(marker))
            {
                using var output = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(output, new BackupOwner(profile.Id, initialIdentity, state.BackupIdentity), JsonFiles.Options);
                output.Flush(true);
            }
            foreach (var relative in inventory.Directories)
                Directory.CreateDirectory(PathSafety.Resolve(profile.BackupDirectory, relative));
            foreach (var file in snapshot)
            {
                token.ThrowIfCancellationRequested();
                Progress?.Invoke(new CopyProgress(state.Files.Count, snapshot.Count, file.RelativePath));
                var destination = PathSafety.Resolve(profile.BackupDirectory, file.RelativePath);
                var existing = FileInventory.HashIfExists(destination);
                if (existing != file.Hash)
                    WriteVerified(PathSafety.Resolve(checkpoint, file.RelativePath), destination, null, file.Hash, "initial-copy", file.RelativePath);
                Record(file.RelativePath, HistoryKind.Added, file.Hash, file.Length,
                    PathSafety.Resolve(checkpoint, file.RelativePath), file.Hash);
                state.Files[file.RelativePath] = new FileRecord
                {
                    BackupHash = file.Hash, Length = file.Length, LastCopiedUtc = DateTimeOffset.UtcNow
                };
            }
            state.Directories = inventory.Directories.ToList();
            state.Initialized = true;
            state.Mode = BackupMode.Stopped;
            state.Notice = L.F($"初回のローカル退避: {checkpoint}。クラウドに同期する場合は、同期の状態も確認してください。");
            Save();
            Log(L.T("初回退避とコピーを完了しました。自動コピーは停止中です。"));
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
            ValidateDestination();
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

    public async Task<ScanResult> SyncAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (state.Mode != BackupMode.Running) throw new SafetyException(L.T("自動コピーは開始されていません。"));
            ValidateRoots(true);
            Progress?.Invoke(new CopyProgress(0, 0, null));
            var inventory = FileInventory.Read(profile.SourceDirectory, token, profile.Filter);
            ValidateDestination();
            // Unmanaged collisions must be checked before any update in this scan.
            foreach (var file in inventory.Files.Values)
                if (!state.Files.ContainsKey(file.RelativePath))
                {
                    var existing = FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, file.RelativePath));
                    if (existing != null && existing != file.Hash)
                        Review(L.F($"新しいファイルのコピー先に異なる内容があります: {file.RelativePath}"));
                }
            EnsureJournal(token);
            var changes = new List<FileChange>();
            var copied = 0;
            var pending = inventory.Files.Values.Count(f => !state.Files.TryGetValue(f.RelativePath, out var known) || known.BackupHash != f.Hash);
            foreach (var relative in inventory.Directories)
                Directory.CreateDirectory(PathSafety.Resolve(profile.BackupDirectory, relative));
            foreach (var file in inventory.Files.Values)
            {
                token.ThrowIfCancellationRequested();
                state.Files.TryGetValue(file.RelativePath, out var record);
                var destination = PathSafety.Resolve(profile.BackupDirectory, file.RelativePath);
                var existing = record?.BackupHash ?? FileInventory.HashIfExists(destination);
                if (file.Hash != existing)
                {
                    Progress?.Invoke(new CopyProgress(copied, pending, file.RelativePath));
                    var stage = NewRecoveryFolder("copy-stage");
                    FileInventory.Capture(profile.SourceDirectory, file.RelativePath, stage, file.Hash);
                    var previous = WriteVerified(PathSafety.Resolve(stage, file.RelativePath), destination, existing, file.Hash, "backup-before-update", file.RelativePath);
                    RemoveStage(stage);
                    Record(file.RelativePath, existing == null ? HistoryKind.Added : HistoryKind.Updated,
                        file.Hash, file.Length, previous, existing);
                    copied++;
                    changes.Add(new FileChange(file.RelativePath, existing == null ? "新規コピー" : "更新", file.Hash, existing));
                    record = new FileRecord { BackupHash = file.Hash, Length = file.Length, LastCopiedUtc = DateTimeOffset.UtcNow };
                    state.Files[file.RelativePath] = record;
                    Save(); // Each completed file is committed; a crash cannot silently skip an update.
                }
                else if (record == null || record.DeletedFromSourceUtc != null)
                {
                    Record(file.RelativePath, HistoryKind.Added, file.Hash, file.Length);
                    state.Files[file.RelativePath] = new FileRecord { BackupHash = file.Hash, Length = file.Length, LastCopiedUtc = DateTimeOffset.UtcNow };
                }
            }
            foreach (var (relative, record) in state.Files)
                if (!inventory.Files.ContainsKey(relative))
                {
                    if (!profile.Filter.Includes(relative)) continue; // Filtered out is not deleted.
                    if (record.DeletedFromSourceUtc == null)
                    {
                        Record(relative, HistoryKind.DeletedAtSource, record.BackupHash, record.Length);
                        record.DeletedFromSourceUtc = DateTimeOffset.UtcNow;
                    }
                    changes.Add(new FileChange(relative, "削除済み・バックアップ保持", null, record.BackupHash));
                }
            state.Directories = inventory.Directories.ToList();
            state.LastScanUtc = DateTimeOffset.UtcNow;
            state.Notice = L.T("ローカルコピーの照合完了。クラウドに同期する場合は、同期の状態も確認してください。");
            Save();
            Log(L.F($"照合完了: コピー {copied} 件、削除済み保持 {state.Files.Values.Count(f => f.DeletedFromSourceUtc != null)} 件。"));
            return new ScanResult(changes, copied, state.Files.Values.Count(f => f.DeletedFromSourceUtc != null), state.LastScanUtc.Value);
        }
        finally { Progress?.Invoke(null); gate.Release(); }
    }

    public async Task BeginRestoreAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token); // Wait for any current write to finish before acknowledging pause.
        try
        {
            if (!state.Initialized) throw new SafetyException(L.T("初回バックアップが未完了です。"));
            state.Mode = BackupMode.Restoring;
            state.Notice = L.T("復元モード。再起動しても自動コピーは再開しません。");
            Save();
            Log(L.T("復元モードに入りました。"));
        }
        finally { gate.Release(); }
    }

    public Task<RestorePlan> PrepareRestoreAsync(IEnumerable<string> relativePaths, string? inputDirectory = null, CancellationToken token = default)
        => PrepareAsync(relativePaths, inputDirectory, null, token);

    private async Task<RestorePlan> PrepareAsync(IEnumerable<string> relativePaths, string? inputDirectory, string? expectedHash, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            ValidateRoots(true);
            var input = PathSafety.Normalize(inputDirectory ?? profile.BackupDirectory);
            PathSafety.EnsureNoLinks(input);
            if (PathSafety.Within(input, profile.SourceDirectory) || PathSafety.Within(profile.SourceDirectory, input))
                throw new SafetyException(L.T("復元元に作業用フォルダーは指定できません。"));
            var paths = relativePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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
                var snapshot = FileInventory.Capture(input, relative, stage, expectedHash);
                items.Add(new RestoreItem(relative, snapshot.Hash, originalHash));
            }
            var plan = new RestorePlan(id, input, stage, items);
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
            ValidateRoots(true);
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
            try
            {
                foreach (var item in plan.Items)
                {
                    token.ThrowIfCancellationRequested();
                    ValidateRoots(true);
                    var staged = PathSafety.Resolve(plan.StageDirectory, item.RelativePath);
                    var length = new FileInfo(staged).Length;
                    WriteVerified(staged,
                        PathSafety.Resolve(profile.SourceDirectory, item.RelativePath), item.OriginalHash,
                        item.StagedHash, "source-write-rollback", item.RelativePath);
                    receipt.Applied.Add(item.RelativePath);
                    JsonFiles.Write(receiptPath, receipt);
                    Record(item.RelativePath, HistoryKind.Restored, item.StagedHash, length,
                        item.OriginalHash == null ? null : PathSafety.Resolve(originals, item.RelativePath), item.OriginalHash);
                    // Acknowledge only the exact destination version chosen for restoration.
                    if (state.Files.TryGetValue(item.RelativePath, out var record))
                    {
                        var destinationHash = FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, item.RelativePath));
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
                Save();
                Log(L.F($"復元を適用しました: {receipt.Applied.Count} 件。退避先: {originals}"));
                return receipt;
            }
            catch (Exception error)
            {
                receipt.Error = error.Message;
                JsonFiles.Write(receiptPath, receipt);
                state.Notice = L.F($"復元が途中で停止しました。復元前のデータ: {originals}");
                Save();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task CompleteRestoreAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            RequireRestoreMode();
            ValidateRoots(true);
            ValidateDestination(false);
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
            if (state.Mode == BackupMode.Running) throw new SafetyException(L.T("自動コピーを停止してください。"));
            ValidateRoots(true);
            EnsureJournal(token);
            var recovery = NewRecoveryFolder("destination-before-reconcile");
            var updates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (relative, record) in state.Files)
            {
                token.ThrowIfCancellationRequested();
                var actual = FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, relative));
                if (actual != record.BackupHash)
                {
                    if (actual != null) FileInventory.Capture(profile.BackupDirectory, relative, recovery, actual);
                    updates.Add(relative, actual);
                }
            }
            JsonFiles.Write(Path.Combine(recovery, ".msys-backup-reconcile.json"), updates);
            foreach (var (relative, hash) in updates)
            {
                var preserved = hash == null ? null : PathSafety.Resolve(recovery, relative);
                var length = preserved == null ? 0 : new FileInfo(preserved).Length;
                Record(relative, HistoryKind.Reconciled, hash, length, preserved, hash);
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

    private void ValidateRoots(bool requireInitialized)
    {
        PathSafety.Validate(profile);
        if (!Directory.Exists(profile.SourceDirectory)) throw new SafetyException(L.T("作業元が見つかりません。削除とは扱いません。"));
        if (!requireInitialized) return;
        if (!state.Initialized) throw new SafetyException(L.T("初回退避とコピーを先に実行してください。"));
        if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != state.SourceIdentity)
            throw new SafetyException(L.T("作業元のフォルダーが入れ替わっています。自動処理を中止します。"));
        if (!Directory.Exists(profile.BackupDirectory) || PathSafety.DirectoryIdentity(profile.BackupDirectory) != state.BackupIdentity)
            throw new SafetyException(L.T("コピー先が消失・入れ替わっています。自動作成や上書きを行いません。"));
        var marker = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
        PathSafety.EnsureNoLinks(marker);
        var owner = JsonFiles.Read<BackupOwner>(marker);
        if (owner != new BackupOwner(profile.Id, state.SourceIdentity, state.BackupIdentity))
            throw new SafetyException(L.T("コピー先の所有情報が一致しません。"));
    }

    private void ValidateDestination(bool enterReview = true)
    {
        foreach (var (relative, record) in state.Files)
            if (FileInventory.HashIfExists(PathSafety.Resolve(profile.BackupDirectory, relative)) != record.BackupHash)
            {
                var message = L.F($"コピー先が変更・削除されています。上書きしません: {relative}");
                if (enterReview) Review(message);
                throw new SafetyException(message);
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

    private string NewRecoveryFolder(string purpose)
    {
        PathSafety.EnsureNoLinks(profile.RecoveryDirectory);
        var folder = Path.Combine(profile.RecoveryDirectory, purpose + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private string? WriteVerified(string stagedFile, string destination, string? expectedHash, string newHash, string purpose, string relative)
    {
        PathSafety.EnsureSingleLinkForWrite(destination);
        using var input = FileInventory.OpenStable(stagedFile);
        if (FileInventory.Hash(input) != newHash) throw new SafetyException(L.T("コピー元の退避データが一致しません。"));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        PathSafety.EnsureSingleLinkForWrite(destination);
        var existed = File.Exists(destination);
        if (existed != (expectedHash != null)) throw new SafetyException(L.F($"確認後にコピー先が変わりました: {relative}"));
        using var output = new FileStream(destination, existed ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.WriteThrough);
        var actual = existed ? FileInventory.Hash(output) : null;
        if (actual != expectedHash) throw new SafetyException(L.F($"確認後にコピー先が変更されました。上書きしません: {relative}"));
        string? previous = null;
        if (existed)
        {
            previous = PathSafety.Resolve(NewRecoveryFolder(purpose), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
            using var rollback = new FileStream(previous, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            output.CopyTo(rollback);
            rollback.Flush(true);
            if (FileInventory.Hash(rollback) != expectedHash) throw new SafetyException(L.T("上書き前の退避データが一致しません。"));
            output.Position = 0;
        }
        try
        {
            input.CopyTo(output);
            output.SetLength(input.Length);
            output.Flush(true);
            if (FileInventory.Hash(output) != newHash) throw new SafetyException(L.T("コピー後の照合に失敗しました。"));
        }
        catch
        {
            if (previous != null)
            {
                using var rollback = FileInventory.OpenStable(previous);
                output.Position = 0;
                rollback.CopyTo(output);
                output.SetLength(rollback.Length);
                output.Flush(true);
            }
            throw;
        }
        return previous;
    }

    private void Save()
    {
        PathSafety.EnsureSingleLinkForWrite(statePath);
        JsonFiles.Write(statePath, state);
        UpdateStatus();
    }

    private void UpdateStatus() => Volatile.Write(ref status, new BackupStatus(state.Initialized, state.Mode,
        state.Files.Count, state.Files.Values.Count(f => f.DeletedFromSourceUtc != null), state.LastScanUtc, state.Notice));

    private void Log(string message)
    {
        var log = Path.Combine(profile.StateDirectory, "activity.log");
        PathSafety.EnsureSingleLinkForWrite(log);
        File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        Message?.Invoke(message);
    }

    public void Dispose() { processLock.Dispose(); gate.Dispose(); }
}
