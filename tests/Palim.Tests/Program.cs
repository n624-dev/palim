using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Palim.Core;

var root = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();
var tests = new (string Name, Func<Task> Run)[]
{
    ("In-use warning defaults on upgrade and persists all six choices", () =>
    {
        var app = Directory.CreateDirectory(Path.Combine(root, "warning")).FullName;
        File.WriteAllText(Path.Combine(app, "folders.json"), """{"SchemaVersion":1}""");
        var catalog = new FolderCatalog(app);
        Equal(InUseWarning.TwentyFourHours, catalog.InUseWarning);
        foreach (var warning in Enum.GetValues<InUseWarning>())
        {
            catalog.InUseWarning = warning;
            Equal(warning, new FolderCatalog(app).InUseWarning);
        }
        ThrowsSync(() => catalog.InUseWarning = (InUseWarning)999);
        return Task.CompletedTask;
    }),
    ("Pending deadlines and fast retries use each file's original age", () =>
    {
        var start = DateTimeOffset.UtcNow;
        var file = new PendingFile("x", "File in use.", start);
        foreach (var (warning, hours) in new[] { (InUseWarning.OneHour, 1), (InUseWarning.EightHours, 8),
            (InUseWarning.TwentyFourHours, 24), (InUseWarning.ThreeDays, 72) })
        {
            False(file.NeedsAttention(warning, start.AddHours(hours).AddTicks(-1)));
            True(file.NeedsAttention(warning, start.AddHours(hours)));
        }
        True(file.NeedsAttention(InUseWarning.Immediately, start));
        False(file.NeedsAttention(InUseWarning.Never, start.AddYears(1)));
        var denied = new PendingFile("y", "アクセスが拒否されました。", start);
        foreach (var warning in Enum.GetValues<InUseWarning>())
        {
            False(denied.NeedsAttention(warning, start.AddMinutes(15).AddTicks(-1)));
            True(denied.NeedsAttention(warning, start.AddMinutes(15)));
            True(new PendingFile("z", "conflict", start).NeedsAttention(warning, start));
        }
        Equal(300, BackupWorker.RetrySeconds(300, [], start));
        Equal(15, BackupWorker.RetrySeconds(300, [file], start.AddSeconds(299)));
        Equal(300, BackupWorker.RetrySeconds(300, [file], start.AddMinutes(5)));
        Equal(15, BackupWorker.RetrySeconds(300, [file, denied with { SinceUtc = start.AddMinutes(4) }], start.AddMinutes(5)));
        Equal(3, BackupWorker.RetrySeconds(3, [file], start));
        return Task.CompletedTask;
    }),
    ("Copy errors use native and HRESULT codes, relative paths and a diagnostic fallback", () =>
    {
        var path = Path.Combine("nested", "item");
        foreach (var code in new[] { 32, 33, 5, 39, 112, 2, 3, 53, 1231, 1326, 206, 223, 19, 1117, 362, 225, 226 })
        {
            var text = CopyError.Describe(new IOException("raw", unchecked((int)0x80070000) | code), path);
            Equal(text, CopyError.Describe(new System.ComponentModel.Win32Exception(code, "raw"), path));
            False(text.Contains("raw"));
            if (code is 32 or 33 or 5 or 206 or 223 or 1117 or 362 or 225 or 226) True(text.Contains(path));
        }
        Equal("localized", CopyError.Describe(new SafetyException("localized")));
        Equal(L.F($"{path} をコピーできませんでした。") + Environment.NewLine + "raw (0x81230005)",
            CopyError.Describe(new IOException("raw", unchecked((int)0x81230005)), path));
        Equal(L.T("コピー元のフォルダーが見つかりません。移動や削除をしていないか確認してください。"),
            CopyError.Describe(new DirectoryNotFoundException(), location: CopyLocation.Source));
        var held = new PendingSet([]);
        True(held.Record(path, new UnauthorizedAccessException("raw")));
        Equal(PendingCause.AccessDenied, held.Files.Single().Cause);
        Equal(L.F($"{path} へのアクセスが拒否されました。権限を確認してください。"), held.Files.Single().Reason);
        return Task.CompletedTask;
    }),
    ("Load and nested scan errors use the same localized descriptions", async () =>
    {
        using var f = new Fixture(root);
        f.Configure(new FileFilter { UseGitIgnore = true });
        var catalog = new FolderCatalog(Path.Combine(f.Root, "app"));
        await using var blocked = new FolderSession(catalog, f.Profile);
        Equal(CopyError.Describe(new System.ComponentModel.Win32Exception(32), location: CopyLocation.Local), blocked.LoadError);
        Equal(blocked.LoadError, blocked.Problem);
        var relative = Path.Combine("nested", ".gitignore");
        f.Write(relative, "x");
        using var locked = File.Open(f.Source(relative), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try { await f.Engine.InitializeAsync(); throw new Exception("Expected a failed scan"); }
        catch (IOException error)
        {
            Equal(L.F($"{relative} は別のアプリが使用中です。閉じるとコピーします。"), CopyError.Describe(error));
        }
        Equal(L.T("このPCの空き容量が足りません。"), CopyError.Describe(new System.ComponentModel.Win32Exception(112), location: CopyLocation.Local));
    }),
    ("Worker retries temporary space and network failures without a notification", async () =>
    {
        async Task Recover(int code, CopyLocation location, string expected)
        {
            using var f = new Fixture(root);
            await f.Engine.InitializeAsync();
            var relative = Path.Combine("nested", "item");
            f.Write(relative, "new");
            var fail = true;
            f.Engine.Progress += progress =>
            {
                if (!fail || progress?.CurrentFile != relative) return;
                fail = false;
                var error = new System.ComponentModel.Win32Exception(code, "raw diagnostic");
                CopyError.At(error, relative, location);
                throw error;
            };
            await using var worker = new BackupWorker(f.Engine);
            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.StatusChanged += () =>
            {
                if (worker.LastError != null) failed.TrySetResult(worker.LastError);
                if (worker.HasSynced) synced.TrySetResult();
            };
            await worker.StartAsync();
            Equal(expected, await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            True(File.ReadAllText(Path.Combine(f.Profile.StateDirectory, "activity.log")).Contains("raw diagnostic"));
            False(File.Exists(f.Backup(relative)));
            await synced.Task.WaitAsync(TimeSpan.FromSeconds(30));
            True(worker.LastError == null);
            Equal("new", f.ReadBackup(relative));
        }
        await Task.WhenAll(
            Recover(112, CopyLocation.Destination, L.T("コピー先の空き容量が足りません。空きができると再開します。")),
            Recover(39, CopyLocation.Local, L.T("このPCの空き容量が足りません。空きができると再開します。")),
            Recover(53, CopyLocation.Destination, L.T("ネットワークに接続できません。つながると再開します。")));
    }),
    ("App startup waits for the standalone command before opening folders", async () =>
    {
        var (catalog, source, backup, _) = TakeoverFolders(root);
        var p = catalog.Propose(source, backup + "2", new());
        catalog.Add(p);
        Task<CommandPipe> startup;
        using (File.Open(Path.Combine(catalog.AppDirectory, "commands.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        await using (var cli = new FolderSession(catalog, p))
        {
            True(cli.LoadError == null);
            startup = CommandPipe.StartAsync(catalog.AppDirectory, c => c.RunAsync(catalog));
            await Task.Delay(600);
            False(startup.IsCompleted);
        }
        await using var pipe = await startup.WaitAsync(TimeSpan.FromSeconds(5));
        await using var app = new FolderSession(catalog, p);
        True(app.LoadError == null);
        Equal(1, (await CommandPipe.SendAsync(catalog.AppDirectory, new BackupCommand("list"))).GetArrayLength());
    }),
    ("Failed history restore before writing releases the hold and preserves resume intent", async () =>
    {
        var area = Path.Combine(root, "unwritten");
        var catalog = new FolderCatalog(Path.Combine(area, "a")) { McpPermission = McpPermission.Execute };
        var p = catalog.Propose(Directory.CreateDirectory(Path.Combine(area, "s")).FullName, Path.Combine(area, "b"), new());
        catalog.Add(p);
        var path = Path.Combine(p.SourceDirectory, "x");
        File.WriteAllText(path, "one");
        string? version;
        await using (var session = new FolderSession(catalog, p))
        {
            await session.InitializeAndStartAsync();
            version = (await session.Engine.ReadHistoryAsync()).Single().PreservedPath;
            using (File.OpenRead(path))
                await Throws(() => new BackupCommand("restore", p.Id, version, true).RunAsync(catalog, [session]));
            True(session.IsRunning);
            True(Directory.EnumerateDirectories(p.RecoveryDirectory, "source-before-restore-*").Any());
            Equal(0, session.Engine.Status.PendingRestores.Count);
        }
        File.WriteAllText(path, "two");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Throws(() => new BackupCommand("restore", p.Id, version, true, true).RunAsync(catalog));
        Equal("two", File.ReadAllText(path));
        await using var reopened = new FolderSession(catalog, p);
        True(reopened.ShouldResume());
        await new BackupCommand("restore", p.Id, version, true).RunAsync(catalog, [reopened]);
        Equal("one", File.ReadAllText(path));
    }),
    ("Removed 1.0 restore does not hold an active sibling or change the removed state", async () =>
    {
        var area = Path.Combine(root, "legacy-restore");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var p = catalog.Propose(source, Path.Combine(area, "b"), new());
        catalog.Add(p);
        File.WriteAllText(Path.Combine(source, "x"), "one");
        await using (var session = new FolderSession(catalog, p))
        {
            await session.Engine.InitializeAsync();
            await session.BeginRestoreAsync();
        }
        JsonFiles.Write(Path.Combine(catalog.AppDirectory, "folders.json"), new CatalogData { Removed = [p] });
        catalog = new FolderCatalog(catalog.AppDirectory);
        var sibling = catalog.Propose(source, Path.Combine(area, "c"), new());
        catalog.Add(sibling);
        await using var active = new FolderSession(catalog, sibling);
        await active.Engine.InitializeAsync();
        Equal("one", File.ReadAllText(Path.Combine(sibling.BackupDirectory, "x")));
        True(BackupEngine.SavedRestore(p));
    }),
    ("Cancelling history restore returns to destination review across restart", async () =>
    {
        var area = Path.Combine(root, "review-cancel");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Directory.CreateDirectory(Path.Combine(area, "s")).FullName, Path.Combine(area, "b"), new());
        catalog.Add(p);
        File.WriteAllText(Path.Combine(p.SourceDirectory, "x"), "one");
        var destination = Path.Combine(p.BackupDirectory, "x");
        await using (var session = new FolderSession(catalog, p))
        {
            await session.Engine.InitializeAsync();
            var entry = (await session.Engine.ReadHistoryAsync()).Single();
            await session.Engine.ResumeAsync();
            File.WriteAllText(destination, "external");
            await Throws(() => session.Engine.FullSyncAsync());
            var before = session.Engine.Status;
            Equal(BackupMode.NeedsReview, before.Mode);
            True(await session.ApplyPreparedAsync(async () =>
            {
                await session.Engine.PrepareHistoryRestoreAsync(entry);
                return null;
            }) == null);
            Equal(before.Mode, session.Engine.Status.Mode);
            Equal(before.Notice, session.Engine.Status.Notice);
        }
        await using var reopened = new FolderSession(catalog, p);
        Equal(BackupMode.NeedsReview, reopened.Engine.Status.Mode);
        Equal("external", File.ReadAllText(destination));
    }),
    ("Retention defaults, upgrade protection and limits survive reload", () =>
    {
        using var fixture = new Fixture(root);
        var app = Directory.CreateDirectory(Path.Combine(fixture.Root, "app")).FullName;
        var path = Path.Combine(app, "folders.json");
        var catalog = new FolderCatalog(app);
        Equal(new RetentionSettings(90), catalog.Retention);
        catalog.Add(fixture.Profile);
        Equal(catalog.Retention, new FolderCatalog(app).Retention);
        foreach (var key in new[] { "Folders", "Removed" })
        {
            JsonFiles.Write(path, new Dictionary<string, BackupProfile[]> { [key] = [fixture.Profile] });
            catalog = new FolderCatalog(app);
            Equal(new RetentionSettings(), catalog.Retention);
            Equal(catalog.Retention, JsonFiles.Read<CatalogData>(path).Retention);
        }
        catalog.SetRetention(new(60, 123));
        ThrowsSync(() => catalog.SetRetention(new(1)));
        ThrowsSync(() => catalog.SetRetention(new(30, -1)));
        Equal(new RetentionSettings(60, 123), new FolderCatalog(app).Retention);
        return Task.CompletedTask;
    }),
    ("Retention previews whole dated folders and applies age then size oldest first", async () =>
    {
        var area = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var profile = catalog.Propose(Path.Combine(area, "source"), Path.Combine(area, "backup"), new FileFilter());
        catalog.Add(profile);
        string Make(string purpose, int days, string content)
        {
            var date = DateTime.UtcNow.AddDays(-days).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var path = Path.Combine(profile.RecoveryDirectory, $"{purpose}-{date}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(path, "docs"));
            File.WriteAllText(Path.Combine(path, "docs", "a.txt"), content);
            return path;
        }
        var recent = Make("initial-source", 1, "last");
        var old = Make("backup-before-update", 40, "old");
        var middle = Make("destination-before-reconcile", 5, "middle");
        var other = Make("unknown", 100, "keep");
        var malformed = Make("initial-source-extra", 100, "keep");
        if (!OperatingSystem.IsWindows())
        {
            var linked = Make("source-write-rollback", 100, "keep");
            Directory.CreateSymbolicLink(Path.Combine(linked, "link"), other);
        }
        var settings = new RetentionSettings(30, 5);
        await using (var session = new FolderSession(catalog, profile))
        {
            Equal(new RetentionPreview(13, 1, 3), await session.Engine.PreviewRetentionAsync(new(30)));
            Equal(new RetentionPreview(13, 2, 9), await session.Engine.PreviewRetentionAsync(settings));
            True(Directory.Exists(old) && Directory.Exists(middle));
            catalog.SetRetention(settings);
        }
        using (var engine = new BackupEngine(profile, catalog))
            True(Directory.Exists(old) && Directory.Exists(middle));
        await using var reopened = new FolderSession(catalog, profile);
        Equal(new RetentionPreview(4, 0, 0), await reopened.Engine.PreviewRetentionAsync(settings));
        False(Directory.Exists(old) || Directory.Exists(middle));
        True(Directory.Exists(recent) && Directory.Exists(other) && Directory.Exists(malformed));
        if (!OperatingSystem.IsWindows()) True(Directory.EnumerateDirectories(profile.RecoveryDirectory, "source-write-rollback-*").Any());
    }),
    ("Retention leaves another folder's source inside recovery untouched", async () =>
    {
        var area = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var profile = catalog.Propose(Path.Combine(area, "source"), Path.Combine(area, "backup"), new FileFilter());
        catalog.Add(profile);
        var source = Path.Combine(profile.RecoveryDirectory, "initial-source-20200101-000000-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        var path = Path.Combine(source, "a.txt");
        File.WriteAllText(path, "keep");
        var other = new FolderCatalog(Path.Combine(area, "old")).Propose(source, Path.Combine(area, "other"), new());
        JsonFiles.Write(Path.Combine(catalog.AppDirectory, "folders.json"), new CatalogData { Folders = [profile, other] });
        catalog = new FolderCatalog(catalog.AppDirectory);
        await using var session = new FolderSession(catalog, profile);
        await Throws(() => session.Engine.PreviewRetentionAsync(catalog.Retention));
        Equal("keep", File.ReadAllText(path));
    }),
    ("Retention protects an active restore across restart and keeps purged history readable", async () =>
    {
        var area = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var profile = catalog.Propose(Path.Combine(area, "source"), Path.Combine(area, "backup"), new FileFilter());
        catalog.Add(profile);
        Directory.CreateDirectory(profile.SourceDirectory);
        var source = Path.Combine(profile.SourceDirectory, "a.txt");
        File.WriteAllText(source, "first");
        RestorePlan plan;
        HistoryEntry entry;
        await using (var session = new FolderSession(catalog, profile))
        {
            var engine = session.Engine;
            await engine.InitializeAsync();
            await engine.ResumeAsync();
            File.WriteAllText(source, "second");
            await engine.SyncAsync();
            entry = (await engine.ReadHistoryAsync()).First();
            await engine.BeginRestoreAsync();
            plan = await engine.PrepareHistoryRestoreAsync(entry);
            catalog.SetRetention(new(null, 1));
        }
        await using var reopened = new FolderSession(catalog, profile);
        var current = reopened.Engine;
        var preview = await current.PreviewRetentionAsync(catalog.Retention);
        True(preview.CurrentBytes > 1 && preview.DeleteCount > 0);
        True(current.GetPreservedPath(entry) != null);
        await current.ApplyRestoreAsync(plan);
        await current.CompleteRestoreAsync();
        await current.ResumeAsync();
        await current.SyncAsync();
        True(current.GetPreservedPath(entry) == null);
        True((await current.ReadHistoryAsync()).Contains(entry));
        Equal("first", File.ReadAllText(source));
        Equal("first", File.ReadAllText(Path.Combine(profile.BackupDirectory, "a.txt")));
        catalog.SetRetention(new(null, 0));
        await current.SyncAsync();
        Equal(0L, (await current.PreviewRetentionAsync(catalog.Retention)).CurrentBytes);
    }),
    ("Only committed live stages are cleaned and legacy stages survive restart", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("docs/a.txt", "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("docs/a.txt", "second");
        await fixture.Engine.SyncAsync();
        var recovery = fixture.Profile.RecoveryDirectory;
        False(Directory.EnumerateDirectories(recovery, "copy-stage-*").Any());
        var old = Directory.CreateDirectory(Path.Combine(recovery, "copy-stage-20200101-000000-" + Guid.NewGuid().ToString("N"), "docs"));
        File.WriteAllText(Path.Combine(old.FullName, "a.txt"), "temporary");
        var nested = Directory.CreateDirectory(Path.Combine(recovery, "restore-stage-old", "copy-stage-old"));
        var other = Directory.CreateDirectory(Path.Combine(recovery, "copy-stage"));
        var file = Path.Combine(recovery, "copy-stage-file");
        File.WriteAllText(file, "keep");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(recovery, "copy-stage-link"), fixture.Profile.SourceDirectory);
            Directory.CreateSymbolicLink(Path.Combine(old.FullName, "link"), fixture.Profile.SourceDirectory);
        }
        fixture.Reopen();
        Equal("temporary", File.ReadAllText(Path.Combine(old.FullName, "a.txt")));
        True(Directory.Exists(nested.FullName) && Directory.Exists(other.FullName) && File.Exists(file));
        Equal("second", fixture.ReadSource("docs/a.txt"));
        True(Directory.Exists(old.Parent!.FullName));
    }),
    ("A snapshot can leave out only the files that cannot be read now", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("docs/a.txt", "first");
        fixture.Write("docs/b.txt", "busy");
        await fixture.Engine.InitializeAsync();
        using (new FileStream(fixture.Source("docs/b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            SnapshotIncompleteException? error = null;
            try { await fixture.Engine.CreateSnapshotAsync(); }
            catch (SnapshotIncompleteException caught) { error = caught; }
            Equal(PendingCause.InUse, error!.Files.Single().Cause);
            var partial = await fixture.Engine.CreateSnapshotAsync(skipUnreadable: true);
            Equal("docs/a.txt", partial.Files.Single().RelativePath.Replace('\\', '/'));
            var listed = (await fixture.Engine.ListSnapshotsAsync()).Single();
            Equal("docs/b.txt", listed.Skipped.Single().Replace('\\', '/'));
        }
        var full = await fixture.Engine.CreateSnapshotAsync();
        Equal(2, full.Files.Count);
        Equal(0, full.Skipped.Count);
    }),
    ("History tracks transitions, tolerates torn lines and restores a verified previous version", async () =>
    {
        using var fixture = new Fixture(root);
        const string name = "docs/a.txt";
        fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write(name, "second");
        fixture.Write("b.txt", "other");
        await fixture.Engine.SyncAsync();
        var entries = await fixture.Engine.ReadHistoryAsync("DOCS/a.txt");
        Equal(2, entries.Count);
        Equal(HistoryKind.Added, entries[1].Kind);
        var update = entries[0];
        Equal(HistoryKind.Updated, update.Kind);
        Equal(6L, update.Length);
        Equal(entries[1].Hash, update.PreservedHash);
        var path = fixture.Engine.GetPreservedPath(update)!;
        Equal("first", File.ReadAllText(path));
        False(Path.IsPathRooted(update.PreservedPath));
        File.AppendAllText(Path.Combine(fixture.Profile.StateDirectory, "history.jsonl"), "{\"TimeUtc\":");
        File.Delete(fixture.Source(name));
        await fixture.Engine.SyncAsync();
        await fixture.Engine.SyncAsync();
        fixture.Reopen();
        entries = await fixture.Engine.ReadHistoryAsync(name);
        Equal(3, entries.Count);
        Equal(HistoryKind.DeletedAtSource, entries[0].Kind);
        fixture.Write(name, "local");
        await fixture.Engine.BeginRestoreAsync();
        File.WriteAllText(path, "tampered");
        await Throws(() => fixture.Engine.PrepareHistoryRestoreAsync(update));
        File.WriteAllText(path, "first");
        var plan = await fixture.Engine.PrepareHistoryRestoreAsync(update);
        fixture.Write(name, "changed");
        await Throws(() => fixture.Engine.ApplyRestoreAsync(plan));
        await fixture.Engine.ApplyRestoreAsync(await fixture.Engine.PrepareHistoryRestoreAsync(update));
        Equal("first", fixture.ReadSource(name));
        var restored = (await fixture.Engine.ReadHistoryAsync(name))[0];
        Equal(HistoryKind.Restored, restored.Kind);
        Equal("changed", File.ReadAllText(fixture.Engine.GetPreservedPath(restored)!));
        await fixture.Engine.CompleteRestoreAsync();
        fixture.WriteBackup(name, "external");
        await fixture.Engine.PreserveDestinationAndReconcileAsync();
        var latest = (await fixture.Engine.ReadHistoryAsync())[0];
        Equal(HistoryKind.Reconciled, latest.Kind);
        Equal("external", File.ReadAllText(fixture.Engine.GetPreservedPath(latest)!));
        File.Delete(path);
        True(fixture.Engine.GetPreservedPath(update) == null);
        Equal(5, (await fixture.Engine.ReadHistoryAsync(name)).Count);
    }),
    ("Legacy import keeps readable versions and syncs past a locked version", async () =>
    {
        using var f = new Fixture(root);
        f.Write("locked", "old");
        f.Write("other", "keep");
        var checkpoint = await f.Engine.InitializeAsync();
        File.Delete(Path.Combine(f.Profile.StateDirectory, "history.jsonl"));
        f.Reopen();
        await f.Engine.ResumeAsync();
        f.Write("locked", "new");
        var path = Path.Combine(checkpoint, "locked");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("new", f.ReadBackup("locked"));
        Equal("old", File.ReadAllText(path));
        var entries = await f.Engine.ReadHistoryAsync();
        True(entries.Any(e => e.RelativePath == "other" && e.PreservedHash != null));
        var skipped = entries.Single(e => e.RelativePath == "locked" && e.Kind == HistoryKind.Added);
        True(f.Engine.GetPreservedPath(skipped) == null);
        False((await f.Engine.VerifyIntegrityAsync()).HistoryComplete);
        f.Reopen();
        await f.Engine.ResumeAsync();
        await f.Engine.SyncAsync();
        f.Reopen();
        True((await f.Engine.VerifyIntegrityAsync()).HistoryComplete);
        var recovered = (await f.Engine.ReadHistoryAsync()).Single(e => e.PreservedPath == skipped.PreservedPath);
        await f.Engine.BeginRestoreAsync();
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareHistoryRestoreAsync(recovered));
        Equal("old", f.ReadSource("locked"));
    }),
    ("Missing history reads dated recovery files in memory and refuses unsafe paths", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.txt", "old");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("a.txt", "new");
        await fixture.Engine.SyncAsync();
        File.Delete(Path.Combine(fixture.Profile.StateDirectory, "history.jsonl"));
        var folder = Directory.EnumerateDirectories(fixture.Profile.RecoveryDirectory, "backup-before-update-*").Single();
        Directory.Move(folder, Path.Combine(fixture.Profile.RecoveryDirectory, "backup-before-update-20200102-030405-" + Guid.NewGuid().ToString("N")));
        fixture.Reopen();
        var entries = await fixture.Engine.ReadHistoryAsync();
        Equal(2, entries.Count);
        var entry = entries.Single(e => e.Kind == HistoryKind.Updated);
        Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), entry.TimeUtc);
        var path = fixture.Engine.GetPreservedPath(entry)!;
        Equal("old", File.ReadAllText(path));
        var escape = entry with { RelativePath = "../a.txt", PreservedPath = Path.Combine(Path.GetDirectoryName(entry.PreservedPath!)!, "..", "a.txt") };
        ThrowsSync(() => fixture.Engine.GetPreservedPath(escape));
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(path);
            File.CreateSymbolicLink(path, fixture.Source("a.txt"));
            ThrowsSync(() => fixture.Engine.GetPreservedPath(entry));
        }
        Equal(OperatingSystem.IsWindows() ? 2 : 1, (await fixture.Engine.ReadHistoryAsync()).Count);
    }),
    ("Every text shown to the user has an English translation with the same values", () =>
    {
        static string Source([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
        var sources = Path.Combine(Path.GetDirectoryName(Source())!, "..", "..", "src");
        var call = new System.Text.RegularExpressions.Regex("""L\.([TF])\(([$@]*)"((?:[^"\\]|\\.)*)"\)""");
        static string[] Values(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"\{\d+[^}]*\}")
            .Select(m => m.Value).Order().ToArray();
        var used = 0;
        foreach (var file in Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
                     .Where(f => Path.GetFileName(f) != "Translations.cs" && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        foreach (System.Text.RegularExpressions.Match match in call.Matches(File.ReadAllText(file)))
        {
            var key = match.Groups[3].Value;
            if (!match.Groups[2].Value.Contains('@')) key = System.Text.RegularExpressions.Regex.Unescape(key);
            if (match.Groups[1].Value == "F")
            {
                // Turn the interpolated text into the composite format that L.F looks up.
                var index = 0;
                key = System.Text.RegularExpressions.Regex.Replace(key, @"\{(?:[^{}:?]|\?[^{}:]*:|\([^()]*\))+(:[^{}]*)?\}",
                    m => "{" + index++ + m.Groups[1].Value + "}");
            }
            True(Translations.English.ContainsKey(key) ? true : throw new Exception($"No English text for: {key}"));
            Equal(string.Join(' ', Values(key)), string.Join(' ', Values(Translations.English[key])));
            used++;
        }
        True(used > 150);
        return Task.CompletedTask;
    }),
    ("Folders on a share are accepted, share roots and device paths are not", () =>
    {
        static BackupProfile With(string destination) => new()
        {
            SourceDirectory = @"C:\palim-test\source", BackupDirectory = destination,
            StateDirectory = @"C:\palim-test\state", RecoveryDirectory = @"C:\palim-test\recovery"
        };
        True(PathSafety.Within(@"\\server\share\a\b", @"\\server\share\a"));
        False(PathSafety.Within(@"\\server\share\ab", @"\\server\share\a"));
        foreach (var refused in new[] { @"\\server\share", @"\\server\share\", @"D:\", @"\\?\C:\palim-test\copy" })
            ThrowsSync(() => PathSafety.Validate(With(refused)));
        return Task.CompletedTask;
    }),
    ("Resident resume needs saved intent, same profile and a stopped initialized engine", async () =>
    {
        using var fixture = new Fixture(root);
        var path = Path.Combine(root, "resident-" + Guid.NewGuid().ToString("N") + ".json");
        var id = fixture.Profile.Id;
        fixture.Write("x.txt", "source");
        ResidentPreferences.Save(path, id, true);
        False(ResidentPreferences.ShouldResume(path, id, fixture.Engine.Status));
        await fixture.Engine.InitializeAsync();
        True(ResidentPreferences.ShouldResume(path, id, fixture.Engine.Status));
        False(ResidentPreferences.ShouldResume(path, "another-profile", fixture.Engine.Status));
        await fixture.Engine.BeginRestoreAsync();
        False(ResidentPreferences.ShouldResume(path, id, fixture.Engine.Status));
        await fixture.Engine.CompleteRestoreAsync();
        ResidentPreferences.Save(path, id, false);
        False(ResidentPreferences.ShouldResume(path, id, fixture.Engine.Status));
    }),
    ("Filters choose files and a filtered file is never treated as deleted", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.md", "code");
        fixture.Write("a.tmp", "binary");
        fixture.Write(".ssh/id", "secret");
        fixture.Write("docs/readme.txt", "text");
        fixture.Configure(new FileFilter { Mode = FilterMode.Exclude, Extensions = [".TMP"], ExcludedFolders = [".ssh"] });
        await fixture.Engine.InitializeAsync();
        True(File.Exists(fixture.Backup("a.md")) && File.Exists(fixture.Backup("docs/readme.txt")));
        False(File.Exists(fixture.Backup("a.tmp")) || Directory.Exists(fixture.Backup(".ssh")));
        fixture.Configure(new FileFilter { Mode = FilterMode.Only, Extensions = [".txt"] });
        await fixture.Engine.ResumeAsync();
        var result = await fixture.Engine.SyncAsync();
        Equal(0, result.RetainedDeleted);
        Equal("code", fixture.ReadBackup("a.md"));
        True((await fixture.Engine.PreviewAsync()).Any(c => c.RelativePath == "a.md" && c.Action == "対象外・バックアップ保持"));
        var summary = SourceSummary.Read(fixture.Profile.SourceDirectory, new FileFilter { Mode = FilterMode.Only, Extensions = [".md"] });
        Equal(1, summary.Included.Count);
        Equal(3, summary.Excluded.Count);
    }),
    ("Preset and size exclusions are opt-in and agree with the source summary", () =>
    {
        using var fixture = new Fixture(root);
        var source = fixture.Profile.SourceDirectory;
        foreach (var name in new[] { "lib/node_modules/a", "BIN/b", "lib/obj/c", "build/d", "dist/e", "x.TMP", "lib/~$x" })
            fixture.Write(name, "x");
        fixture.Write("large", "1234");
        fixture.Write("limit", "123");
        fixture.Write("empty", "");
        var old = JsonSerializer.Deserialize<FileFilter>("{}")!;
        Equal(10, FileInventory.Read(source, filter: old).Files.Count);
        var filter = old with { EnabledPresets = FileFilter.Presets.Select(p => p.Id).ToArray(), MaxFileSizeBytes = 3 };
        var summary = SourceSummary.Read(source, filter);
        Equal("empty,limit", string.Join(',', summary.Included));
        Equal(8, summary.Excluded.Count);
        Equal(3L, summary.IncludedBytes);
        var saved = JsonSerializer.Deserialize<FileFilter>(JsonSerializer.Serialize(filter))!;
        var inventory = FileInventory.Read(source, filter: saved);
        Equal("empty,limit", string.Join(',', inventory.Files.Keys.Order()));
        Equal("lib", inventory.Directories.Single());
        Equal("empty", SourceSummary.Read(source, filter with { MaxFileSizeBytes = 0 }).Included.Single());
        return Task.CompletedTask;
    }),
    ("Ignore files apply in order within their own subtree, even when excluded themselves", () =>
    {
        using var fixture = new Fixture(root);
        var source = fixture.Profile.SourceDirectory;
        fixture.Write(".gitignore", "# comment\n.gitignore\n/root.txt\n*.log\ncache/\n!cache/keep\na/**/x?.txt\n");
        fixture.Write("sub/.gitignore", "!keep.log\n/local\n");
        string[] included = ["sub/root.txt", "sub/keep.log", "sub/deep/local", "other/local", "cache", "a/x12.txt"];
        string[] excluded = ["root.txt", "keep.log", "sub/drop.log", "sub/local", "sub/cache/keep", "a/x1.txt", "a/b/c/x2.txt"];
        foreach (var name in included.Concat(excluded)) fixture.Write(name, "x");
        Equal(15, FileInventory.Read(source).Files.Count);
        var filter = new FileFilter { UseGitIgnore = true };
        var summary = SourceSummary.Read(source, filter);
        var inventory = FileInventory.Read(source, filter: filter);
        Equal(included.Length, inventory.Files.Count);
        Equal(excluded.Length + 2, summary.Excluded.Count);
        foreach (var name in included)
        {
            var relative = name.Replace('/', Path.DirectorySeparatorChar);
            True(inventory.Files.ContainsKey(relative) && summary.Included.Contains(relative));
        }
        return Task.CompletedTask;
    }),
    ("An unreadable ignore file stops both scans before recording a deletion", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Configure(new FileFilter { UseGitIgnore = true });
        fixture.Write("x", "old");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        File.Delete(fixture.Source("x"));
        fixture.Write(".gitignore", "x");
        using var locked = File.Open(fixture.Source(".gitignore"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ThrowsSync(() => SourceSummary.Read(fixture.Profile.SourceDirectory, fixture.Profile.Filter));
        await Throws(() => fixture.Engine.SyncAsync());
        Equal(0, fixture.Engine.Status.RetainedDeleted);
        Equal("old", fixture.ReadBackup("x"));
    }),
    ("Preview and sync retain excluded backups and distinguish actual deletions", async () =>
    {
        using var fixture = new Fixture(root);
        foreach (var name in new[] { "large", "sub/x", "cache/y", "a.tmp", "gone" }) fixture.Write(name, "old");
        await fixture.Engine.InitializeAsync();
        fixture.Write("large", "larger");
        fixture.Write("sub/.gitignore", "/x");
        fixture.Write(".gitignore", "cache/");
        File.Delete(fixture.Source("cache/y"));
        File.Delete(fixture.Source("gone"));
        fixture.Configure(new FileFilter { EnabledPresets = ["temporary"], UseGitIgnore = true, MaxFileSizeBytes = 3 });
        await fixture.Engine.ResumeAsync();
        var preview = await fixture.Engine.PreviewAsync();
        Equal(4, preview.Count(c => c.Action == "対象外・バックアップ保持"));
        Equal("gone", preview.Single(c => c.Action == "削除済み・バックアップ保持").RelativePath);
        Equal(1, (await fixture.Engine.SyncAsync()).RetainedDeleted);
        fixture.Write("gone", "larger");
        Equal(0, (await fixture.Engine.SyncAsync()).RetainedDeleted);
        foreach (var name in new[] { "large", "sub/x", "cache/y", "a.tmp", "gone" }) Equal("old", fixture.ReadBackup(name));
        fixture.Write("large", "new");
        await fixture.Engine.SyncAsync();
        Equal("new", fixture.ReadBackup("large"));
    }),
    ("Folder list migrates one old folder, rejects overlaps and reuses a removed identity", async () =>
    {
        var area = Path.Combine(root, "catalog-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(area, "app");
        Directory.CreateDirectory(Path.Combine(area, "one"));
        Directory.CreateDirectory(app);
        var old = new BackupProfile { SourceDirectory = Path.Combine(area, "one"), BackupDirectory = Path.Combine(area, "one-copy"),
            StateDirectory = Path.Combine(app, "profiles", "x", "state"), RecoveryDirectory = Path.Combine(app, "profiles", "x", "recovery") };
        JsonFiles.Write(Path.Combine(app, "settings.json"), old);
        ResidentPreferences.Save(Path.Combine(app, "resident.json"), old.Id, true);
        var catalog = new FolderCatalog(app);
        Equal(new RetentionSettings(), new FolderCatalog(app).Retention);
        Equal(old.Id, catalog.Folders.Single().Id);
        True(File.Exists(catalog.ResumePath(old.Id)));
        await Throws(() => Task.FromResult(catalog.Propose(Path.Combine(area, "one", "sub"), Path.Combine(area, "z"), new FileFilter())));
        await Throws(() => Task.FromResult(catalog.Propose(Path.Combine(area, "two"), Path.Combine(area, "one-copy"), new FileFilter())));
        var second = catalog.Propose(Path.Combine(area, "two"), Path.Combine(area, "two-copy"), new FileFilter());
        catalog.Add(second);
        catalog.Remove(second.Id);
        Equal(1, new FolderCatalog(app).Folders.Count);
        Equal(second.Id, catalog.Propose(second.SourceDirectory, second.BackupDirectory, new FileFilter()).Id);
    }),
    ("A folder session reports health from initialization to restore", async () =>
    {
        var area = Path.Combine(root, "session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(area, "source"));
        File.WriteAllText(Path.Combine(area, "source", "x.txt"), "x");
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var profile = catalog.Propose(Path.Combine(area, "source"), Path.Combine(area, "backup"), new FileFilter());
        catalog.Add(profile);
        await using var session = new FolderSession(catalog, profile);
        Equal(FolderHealth.NotReady, session.Health);
        await session.InitializeAndStartAsync();
        for (var i = 0; i < 200 && session.Health != FolderHealth.UpToDate; i++) await Task.Delay(100);
        Equal(FolderHealth.UpToDate, session.Health);
        await session.ShutdownAsync();
        True(session.ShouldResume());
        await session.PauseAsync();
        Equal(FolderHealth.Paused, session.Health);
        False(session.ShouldResume());
        await session.BeginRestoreAsync();
        Equal(FolderHealth.Restoring, session.Health);
    }),
    ("Preview does not create destination or modify source", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("note.txt", "original");
        var plan = await fixture.Engine.PreviewAsync();
        Equal("新規コピー", plan.Single().Action);
        False(Directory.Exists(fixture.Profile.BackupDirectory));
        Equal("original", fixture.ReadSource("note.txt"));
    }),
    ("Initialization captures complete source including hidden and empty directories", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("nested/note.txt", "original");
        fixture.Write(".bashrc", "config");
        Directory.CreateDirectory(Path.Combine(fixture.Profile.SourceDirectory, "empty"));
        var checkpoint = await fixture.Engine.InitializeAsync();
        Equal("original", File.ReadAllText(Path.Combine(checkpoint, "nested/note.txt")));
        Equal("config", fixture.ReadBackup(".bashrc"));
        True(Directory.Exists(Path.Combine(fixture.Profile.BackupDirectory, "empty")));
        Equal(BackupMode.Stopped, fixture.Engine.Status.Mode);
    }),
    ("Existing divergent destination is never overwritten on initialization", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "source");
        fixture.WriteBackup("x.txt", "cloud-only");
        await Throws(() => fixture.Engine.InitializeAsync());
        Equal("cloud-only", fixture.ReadBackup("x.txt"));
        Equal("source", fixture.ReadSource("x.txt"));
    }),
    ("Source changes copy by content and old backup is retained locally", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "first");
        await fixture.Engine.InitializeAsync();
        var timestamp = File.GetLastWriteTimeUtc(fixture.Source("x.txt"));
        fixture.Write("x.txt", "other");
        File.SetLastWriteTimeUtc(fixture.Source("x.txt"), timestamp);
        await fixture.Engine.ResumeAsync();
        var result = await fixture.Engine.SyncAsync();
        Equal(1, result.Copied);
        Equal("other", fixture.ReadBackup("x.txt"));
        True(Directory.EnumerateFiles(fixture.Profile.RecoveryDirectory, "x.txt", SearchOption.AllDirectories)
            .Any(path => path.Contains("backup-before-update") && File.ReadAllText(path) == "first"));
        Equal(0, (await fixture.Engine.SyncAsync()).Copied);
    }),
    ("Source deletion retains backup and records deletion", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "preserve");
        await fixture.Engine.InitializeAsync();
        File.Delete(fixture.Source("x.txt"));
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).RetainedDeleted);
        Equal("preserve", fixture.ReadBackup("x.txt"));
        fixture.Write("x.txt", "preserve");
        Equal(0, (await fixture.Engine.SyncAsync()).RetainedDeleted);
    }),
    ("Cloud restoration outside restore mode pauses instead of overwriting", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "source-current");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.WriteBackup("x.txt", "cloud-restored");
        await Throws(() => fixture.Engine.SyncAsync());
        Equal(BackupMode.NeedsReview, fixture.Engine.Status.Mode);
        Equal("cloud-restored", fixture.ReadBackup("x.txt"));
        Equal("source-current", fixture.ReadSource("x.txt"));
    }),
    ("Restore preserves originals and requires explicit completion and restart", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "current");
        fixture.Write("untouched.txt", "keep");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.BeginRestoreAsync();
        fixture.WriteBackup("x.txt", "older");
        var plan = await fixture.Engine.PrepareRestoreAsync(["x.txt"]);
        Equal("current", fixture.ReadSource("x.txt"));
        var receipt = await fixture.Engine.ApplyRestoreAsync(plan);
        Equal("older", fixture.ReadSource("x.txt"));
        Equal("current", File.ReadAllText(Path.Combine(receipt.OriginalDirectory, "x.txt")));
        Equal("keep", fixture.ReadSource("untouched.txt"));
        True(receipt.Completed);
        Equal(BackupMode.Restoring, fixture.Engine.Status.Mode);
        await Throws(() => fixture.Engine.ResumeAsync());
        await fixture.Engine.CompleteRestoreAsync();
        Equal(BackupMode.Stopped, fixture.Engine.Status.Mode);
        await fixture.Engine.ResumeAsync();
        Equal(0, (await fixture.Engine.SyncAsync()).Copied);
    }),
    ("Restore mode survives application restart", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "current");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.BeginRestoreAsync();
        fixture.Reopen();
        Equal(BackupMode.Restoring, fixture.Engine.Status.Mode);
        await Throws(() => fixture.Engine.SyncAsync());
        await Throws(() => fixture.Engine.ResumeAsync());
    }),
    ("Application startup never resumes running backup", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "current");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("x.txt", "not-copied");
        fixture.Reopen();
        Equal(BackupMode.Stopped, fixture.Engine.Status.Mode);
        Equal("current", fixture.ReadBackup("x.txt"));
    }),
    ("Source changes after preview prevent every restore write", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.md", "a-current");
        fixture.Write("b.md", "b-current");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.BeginRestoreAsync();
        fixture.WriteBackup("a.md", "a-old");
        fixture.WriteBackup("b.md", "b-old");
        var plan = await fixture.Engine.PrepareRestoreAsync(["a.md", "b.md"]);
        fixture.Write("b.md", "still-editing");
        await Throws(() => fixture.Engine.ApplyRestoreAsync(plan));
        Equal("a-current", fixture.ReadSource("a.md"));
        Equal("still-editing", fixture.ReadSource("b.md"));
    }),
    ("Deleted source file can be restored from retained backup", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("nested/x.txt", "recover");
        await fixture.Engine.InitializeAsync();
        File.Delete(fixture.Source("nested/x.txt"));
        await fixture.Engine.ResumeAsync();
        await fixture.Engine.SyncAsync();
        await fixture.Engine.BeginRestoreAsync();
        var plan = await fixture.Engine.PrepareRestoreAsync(["nested/x.txt"]);
        await fixture.Engine.ApplyRestoreAsync(plan);
        Equal("recover", fixture.ReadSource("nested/x.txt"));
    }),
    ("Downloaded versions can restore without changing destination expectation", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "current");
        await fixture.Engine.InitializeAsync();
        var imported = Path.Combine(fixture.Root, "downloaded");
        Directory.CreateDirectory(imported);
        File.WriteAllText(Path.Combine(imported, "x.txt"), "downloaded-old");
        await fixture.Engine.BeginRestoreAsync();
        await fixture.Engine.ApplyRestoreAsync(await fixture.Engine.PrepareRestoreAsync(["x.txt"], imported));
        await fixture.Engine.CompleteRestoreAsync();
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("downloaded-old", fixture.ReadBackup("x.txt"));
    }),
    ("Missing source folder is not treated as mass deletion", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "keep");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        Directory.Move(fixture.Profile.SourceDirectory, fixture.Profile.SourceDirectory + "-offline");
        await Throws(() => fixture.Engine.SyncAsync());
        Equal("keep", fixture.ReadBackup("x.txt"));
        Equal(0, fixture.Engine.Status.RetainedDeleted);
    }),
    ("Locked source is retried without writing partial destination", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "before");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("x.txt", "after");
        using (var held = new FileStream(fixture.Source("x.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fixture.Write("other.txt", "other");
            var successful = fixture.Engine.LastSuccessfulScanUtc;
            True(successful != null);
            Equal(1, (await fixture.Engine.SyncAsync()).Copied);
            Equal("other", fixture.ReadBackup("other.txt"));
            Equal("before", fixture.ReadBackup("x.txt"));
            Equal(0, fixture.Engine.Status.RetainedDeleted);
            var pending = fixture.Engine.PendingFiles.Single();
            Equal("x.txt", pending.RelativePath);
            True(pending.Reason.Length > 0);
            fixture.Reopen();
            Equal(pending, fixture.Engine.PendingFiles.Single());
            await fixture.Engine.ResumeAsync();
            await fixture.Engine.SyncAsync();
            Equal(pending, fixture.Engine.PendingFiles.Single());
            Equal(successful, fixture.Engine.LastSuccessfulScanUtc);
            Equal(pending, (await fixture.Engine.PreviewAsync()).Single(c => c.RelativePath == "x.txt").Pending);
        }
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("after", fixture.ReadBackup("x.txt"));
        Equal(0, fixture.Engine.Status.PendingCount);
        Equal(fixture.Engine.Status.LastScanUtc, fixture.Engine.LastSuccessfulScanUtc);
    }),
    ("Initial copy, preview and summary skip individual held files", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("first.txt", "one");
        fixture.Write("second.txt", "two");
        fixture.Write("third.txt", "three");
        fixture.WriteBackup("second.txt", "two");
        using (File.Open(fixture.Source("first.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (File.Open(fixture.Backup("second.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var summary = SourceSummary.Read(fixture.Profile.SourceDirectory, new FileFilter());
            Equal(2, summary.Included.Count);
            Equal("first.txt", summary.PendingFiles.Single().RelativePath);
            var preview = await fixture.Engine.PreviewAsync();
            Equal(2, preview.Count(c => c.Action == L.T("保留中") && !c.CanSelectForRestore));
            Equal("third.txt", preview.Single(c => c.CanSelectForRestore).RelativePath);
            var checkpoint = await fixture.Engine.InitializeAsync();
            Equal("two", File.ReadAllText(Path.Combine(checkpoint, "second.txt")));
            Equal("three", fixture.ReadBackup("third.txt"));
            Equal(2, fixture.Engine.Status.PendingCount);
            True(fixture.Engine.LastSuccessfulScanUtc == null);
            await fixture.Engine.ResumeAsync();
            await fixture.Engine.SyncAsync();
            Equal(2, fixture.Engine.Status.PendingCount);
        }
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal(0, fixture.Engine.Status.PendingCount);
        Equal("one", fixture.ReadBackup("first.txt"));
    }),
    ("Locked destination delays review without authorizing overwrite", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("item.txt", "original");
        await fixture.Engine.InitializeAsync();
        fixture.WriteBackup("item.txt", "external");
        fixture.Write("other.txt", "other");
        using (File.Open(fixture.Backup("item.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await fixture.Engine.ResumeAsync();
            Equal(1, (await fixture.Engine.SyncAsync()).Copied);
            Equal("item.txt", fixture.Engine.PendingFiles.Single().RelativePath);
        }
        await Throws(() => fixture.Engine.SyncAsync());
        Equal(BackupMode.NeedsReview, fixture.Engine.Status.Mode);
        Equal("external", fixture.ReadBackup("item.txt"));
    }),
    ("Read-only destination is pending until writable", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("item.txt", "old");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("item.txt", "new");
        fixture.Write("other.txt", "other");
        var path = fixture.Backup("item.txt");
        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            Equal(1, (await fixture.Engine.SyncAsync()).Copied);
            Equal("old", fixture.ReadBackup("item.txt"));
            var pending = fixture.Engine.PendingFiles.Single();
            Equal(L.F($"{pending.RelativePath} へのアクセスが拒否されました。権限を確認してください。"), pending.Reason);
        }
        finally { File.SetAttributes(path, attributes); }
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("new", fixture.ReadBackup("item.txt"));
    }),
    ("Initial retry updates only published versions after interruption", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "first");
        f.Write("b", "second");
        f.WriteBackup("b", "second");
        f.Write("c", "last");
        f.Engine.Progress += progress =>
        {
            if (progress?.CurrentFile == "c") throw new IOException("Interrupted");
        };
        await Throws(() => f.Engine.InitializeAsync());
        Equal("first", f.ReadBackup("a"));
        var journal = Directory.GetFiles(f.Profile.StateDirectory, "initial-*.jsonl").Single();
        var unrelated = Path.Combine(f.Profile.StateDirectory, $"initial-{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(unrelated, "unrelated");
        f.Reopen();
        f.Write("a", "edited");
        f.Write("b", "edited");
        await Throws(() => f.Engine.InitializeAsync());
        Equal("second", f.ReadBackup("b"));
        f.Write("b", "second");
        f.WriteBackup("a", "external");
        await Throws(() => f.Engine.InitializeAsync());
        Equal("external", f.ReadBackup("a"));
        f.WriteBackup("a", "first");
        await f.Engine.InitializeAsync();
        Equal("edited", f.ReadBackup("a"));
        Equal("last", f.ReadBackup("c"));
        False(File.Exists(journal));
        Equal(unrelated, Directory.GetFiles(f.Profile.StateDirectory, "initial-*.jsonl").Single());
        Equal("unrelated", File.ReadAllText(unrelated));
    }),
    ("Interrupted new backup publication retries without review", async () =>
    {
        using var f = new Fixture(root);
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        f.Write("new", "complete");
        using var broken = new InterruptedStream();
        ThrowsSync(() => f.Engine.WriteVerified(broken, f.Profile.BackupDirectory, null,
            FileInventory.Hash(broken), "backup-before-update", "new", out _, new PendingSet([])));
        False(File.Exists(f.Backup("new")));
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("complete", f.ReadBackup("new"));
        Equal(BackupMode.Running, f.Engine.Status.Mode);
    }),
    ("A crash at any point of a scan keeps copying and lists each previous version once", async () =>
    {
        // Destination of the last intent, whether the history was already appended, and the expected outcome.
        foreach (var (written, appended, torn) in new[] { ("old b", false, false), ("new b", false, false),
            ("new b", true, false), ("old b", false, true) })
        {
            using var f = await CrashedScan(root, written, appended, torn);
            var history = (await f.Engine.ReadHistoryAsync()).Where(e => e.Kind == HistoryKind.Updated).ToArray();
            Equal(written == "new b" ? 2 : 1, history.Length);
            foreach (var name in new[] { "a", "b", "c" }) f.Write(name, "next " + name);
            await f.Engine.ResumeAsync();
            Equal(3, (await f.Engine.SyncAsync()).Copied);
            Equal(BackupMode.Running, f.Engine.Status.Mode);
            f.Reopen();
            history = (await f.Engine.ReadHistoryAsync()).Where(e => e.Kind == HistoryKind.Updated).ToArray();
            string Versions(string name) => string.Join(",", history.Where(e => e.RelativePath == name).Reverse()
                .Select(e => File.ReadAllText(f.Engine.GetPreservedPath(e)!)));
            Equal("old a,new a", Versions("a"));
            Equal(written == "new b" ? "old b,new b" : "old b", Versions("b"));
            Equal("old c", Versions("c"));
            Equal("next b", f.ReadBackup("b"));
            True((await f.Engine.VerifyIntegrityAsync()).HistoryComplete);
            False(Directory.GetFiles(f.Profile.StateDirectory, "sync-*").Any());
        }
    }),
    ("A half-written destination asks for review and still lists the previous version", async () =>
    {
        using var f = await CrashedScan(root, "ne");
        await Throws(() => f.Engine.ResumeAsync());
        Equal(BackupMode.NeedsReview, f.Engine.Status.Mode);
        Equal("ne", f.ReadBackup("b"));
        f.Reopen();
        var entry = (await f.Engine.ReadHistoryAsync()).Single(e => e.RelativePath == "b" && e.Kind == HistoryKind.Updated);
        Equal("old b", File.ReadAllText(f.Engine.GetPreservedPath(entry)!));
        await f.Engine.PreserveDestinationAndReconcileAsync();
        await f.Engine.ResumeAsync();
        await f.Engine.SyncAsync();
        Equal("new b", f.ReadBackup("b"));
        Equal(2, (await f.Engine.ReadHistoryAsync()).Count(e => e.RelativePath == "b" && e.Kind == HistoryKind.Updated));
    }),
    ("A write cut off by a pulled drive asks for review even if the file times look unchanged", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "old");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        await f.Engine.SyncAsync();
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var state = (BackupState)typeof(BackupEngine).GetField("state", hidden)!.GetValue(f.Engine)!;
        var record = state.Files["a"];
        // Some of the new content arrived, but NTFS lost the new times with the drive.
        f.WriteBackup("a", "nel");
        using (var output = File.OpenRead(f.Backup("a"))) record.DestinationStamp = FileStamp.Read(output);
        f.Write("a", "new");
        typeof(BackupEngine).GetField("writing", hidden)!.SetValue(f.Engine, new HistoryEntry(DateTimeOffset.UtcNow, "a",
            HistoryKind.Updated, FileInventory.HashIfExists(f.Source("a")), 3, null, record.BackupHash));
        typeof(BackupEngine).GetMethod("AbandonWrites", hidden)!.Invoke(f.Engine, null);
        await Throws(() => f.Engine.SyncAsync());
        Equal(BackupMode.NeedsReview, f.Engine.Status.Mode);
        Equal("nel", f.ReadBackup("a"));
    }),
    ("A crashed scan still detects later destination changes", async () =>
    {
        using var f = await CrashedScan(root, "new b");
        f.WriteBackup("a", "external");
        await Throws(() => f.Engine.ResumeAsync());
        Equal(BackupMode.NeedsReview, f.Engine.Status.Mode);
        Equal("external", f.ReadBackup("a"));
    }),
    ("A crashed scan settles after the destination returns", async () =>
    {
        using var f = await CrashedScan(root, "new b");
        var away = Path.Combine(f.Root, "away");
        Directory.Move(f.Profile.BackupDirectory, away);
        f.Reopen();
        await Throws(() => f.Engine.ResumeAsync());
        var entry = (await f.Engine.ReadHistoryAsync()).Single(e => e.RelativePath == "b" && e.Kind == HistoryKind.Updated);
        Equal("old b", File.ReadAllText(f.Engine.GetPreservedPath(entry)!));
        Directory.Move(away, f.Profile.BackupDirectory);
        f.Reopen();
        Equal(0, (await f.Engine.VerifyIntegrityAsync()).Problems.Count);
        await f.Engine.ResumeAsync();
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal(1, (await f.Engine.ReadHistoryAsync()).Count(e => e.RelativePath == "b" && e.Kind == HistoryKind.Updated));
    }),
    ("A crash after publishing a new file accepts it even if the source changed", async () =>
    {
        foreach (var published in new[] { true, false })
        {
            using var f = new Fixture(root);
            await f.Engine.InitializeAsync();
            await f.Engine.ResumeAsync();
            f.Write("a", "first");
            f.Write("b", "second");
            var crash = CaptureAt(f, "b");
            await f.Engine.SyncAsync();
            File.Delete(f.Backup("b"));
            if (!published) File.Delete(f.Backup("a"));
            crash(null);
            f.Write("a", "edited");
            await f.Engine.ResumeAsync();
            Equal(2, (await f.Engine.SyncAsync()).Copied);
            Equal("edited", f.ReadBackup("a"));
            Equal(published ? 1 : 0, (await f.Engine.ReadHistoryAsync()).Count(e => e.Kind == HistoryKind.Updated));
        }
    }),
    ("A stopped scan saves the copies it finished", async () =>
    {
        using var f = new Fixture(root);
        foreach (var name in new[] { "a", "b" }) f.Write(name, "old");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        foreach (var name in new[] { "a", "b" }) f.Write(name, "new");
        void Stop(CopyProgress? progress) { if (progress?.CurrentFile == "b") throw new IOException("Interrupted"); }
        f.Engine.Progress += Stop;
        await Throws(() => f.Engine.SyncAsync());
        f.Engine.Progress -= Stop;
        False(Directory.GetFiles(f.Profile.StateDirectory, "sync-*").Any());
        Equal(1, (await f.Engine.ReadHistoryAsync()).Count(e => e.Kind == HistoryKind.Updated));
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal(2, (await f.Engine.ReadHistoryAsync()).Count(e => e.Kind == HistoryKind.Updated));
        Equal(BackupMode.Running, f.Engine.Status.Mode);
    }),
    ("A leftover write journal never applies to a state saved after it", async () =>
    {
        using var f = new Fixture(root);
        foreach (var name in new[] { "a", "b" }) f.Write(name, "one");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        foreach (var name in new[] { "a", "b" }) f.Write(name, "two");
        string? journal = null;
        var bytes = Array.Empty<byte>();
        f.Engine.Progress += progress =>
        {
            if (progress?.CurrentFile != "b" || journal != null) return;
            journal = Directory.GetFiles(f.Profile.StateDirectory, "sync-*.jsonl").Single();
            using var input = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            bytes = copy.ToArray();
        };
        await f.Engine.SyncAsync();
        f.Write("a", "three");
        await f.Engine.SyncAsync();
        File.WriteAllBytes(journal!, bytes); // As if removing it had failed.
        f.Reopen();
        await f.Engine.ResumeAsync();
        Equal(0, (await f.Engine.SyncAsync()).Copied);
        Equal(3, (await f.Engine.ReadHistoryAsync()).Count(e => e.Kind == HistoryKind.Updated));
    }),
    ("A scan saves the state once, not once per file", async () =>
    {
        using var f = new Fixture(root);
        for (var i = 0; i < 20; i++) f.Write($"{i:00}", "old");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        await f.Engine.SyncAsync();
        for (var i = 0; i < 20; i++) f.Write($"{i:00}", "new");
        var path = Path.Combine(f.Profile.StateDirectory, "state.json");
        var before = File.ReadAllText(path);
        var files = 0;
        f.Engine.Progress += progress =>
        {
            if (progress?.CurrentFile == null) return;
            files++;
            Equal(before, File.ReadAllText(path)); // Every save stores a new state.
        };
        Equal(20, (await f.Engine.SyncAsync()).Copied);
        Equal(20, files);
        False(before == File.ReadAllText(path));
    }),
    ("A changing source holds only that file until stable", async () =>
    {
        using var f = new Fixture(root);
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        f.Write("a", "log");
        f.Write("b", "other");
        void Change(CopyProgress? progress)
        {
            if (progress?.CurrentFile == "a") File.AppendAllText(f.Source("a"), "!");
        }
        f.Engine.Progress += Change;
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("other", f.ReadBackup("b"));
        Equal("a", f.Engine.PendingFiles.Single().RelativePath);
        False(File.Exists(f.Backup("a")));
        f.Engine.Progress -= Change;
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("log!", f.ReadBackup("a"));
    }),
    ("File and folder swaps preserve both destinations through reconciliation", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "old file");
        f.Write("b/child", "old child");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        File.Delete(f.Source("a"));
        f.Write("a/nested/child", "new child");
        Directory.Delete(f.Source("b"), true);
        f.Write("b", "new file");
        f.Write("z", "other");
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("other", f.ReadBackup("z"));
        True(f.Engine.PendingFiles.Any(p => p.RelativePath == "a"));
        True(f.Engine.PendingFiles.Any(p => p.RelativePath == "b"));
        f.Reopen();
        await f.Engine.PreserveDestinationAndReconcileAsync();
        await f.Engine.ResumeAsync();
        f.Write("z", "updated");
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("old file", f.ReadBackup("a"));
        Equal("old child", f.ReadBackup("b/child"));
        Equal("updated", f.ReadBackup("z"));
    }),
    ("A destination locked after preflight holds only that update", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("first.txt", "old");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("first.txt", "new");
        fixture.Write("second.txt", "other");
        FileStream? held = null;
        void Hold(CopyProgress? progress)
        {
            if (progress?.CurrentFile == "first.txt")
                held = File.Open(fixture.Backup("first.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        }
        fixture.Engine.Progress += Hold;
        try
        {
            Equal(1, (await fixture.Engine.SyncAsync()).Copied);
            Equal("first.txt", fixture.Engine.PendingFiles.Single().RelativePath);
            Equal("other", fixture.ReadBackup("second.txt"));
            held!.Dispose();
            Equal(0, (await fixture.Engine.SyncAsync()).Copied);
            Equal(1, fixture.Engine.PendingCount);
        }
        finally { fixture.Engine.Progress -= Hold; held?.Dispose(); }
        Equal("old", fixture.ReadBackup("first.txt"));
        False(Directory.EnumerateDirectories(fixture.Profile.RecoveryDirectory, "copy-stage-*").Any());
        fixture.Reopen();
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("new", fixture.ReadBackup("first.txt"));
    }),
    ("Older state uses the previous complete comparison as the last successful scan", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("item.txt", "original");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        var scan = await fixture.Engine.SyncAsync();
        await fixture.Engine.StopAsync();
        fixture.Engine.Dispose();
        var path = Path.Combine(fixture.Profile.StateDirectory, "state.json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        state.Remove("PendingFiles");
        state.Remove("LastSuccessfulScanUtc");
        File.WriteAllText(path, state.ToJsonString());
        fixture.Reopen();
        Equal(0, fixture.Engine.PendingCount);
        Equal(scan.CompletedUtc, fixture.Engine.LastSuccessfulScanUtc);
    }),
    ("Worker retries a held destination without a source notification", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("item.txt", "old");
        await fixture.Engine.InitializeAsync();
        fixture.Engine.Dispose();
        var catalog = new FolderCatalog(Path.Combine(fixture.Root, "app"));
        var profile = fixture.Profile with { ScanIntervalSeconds = 300 };
        catalog.Add(profile);
        await using var session = new FolderSession(catalog, profile);
        fixture.Write("item.txt", "new");
        using (File.Open(fixture.Backup("item.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await session.StartAsync();
            for (var i = 0; i < 100 && session.Status?.LastScanUtc == null; i++) await Task.Delay(100);
            True(session.Status?.LastScanUtc != null);
            // The scan is recorded a moment before the session stops reporting that it is copying.
            for (var i = 0; i < 100 && session.Health == FolderHealth.Copying; i++) await Task.Delay(100);
            Equal(1, session.PendingCount);
            Equal(FolderHealth.UpToDate, session.Health);
            True(session.Problem == null);
            var row = (await new BackupCommand("status").RunAsync(catalog, [session]))[0];
            Equal(1, row.GetProperty("PendingCount").GetInt32());
            Equal("UpToDate", row.GetProperty("Health").GetString());
            catalog.InUseWarning = InUseWarning.Immediately;
            Equal(FolderHealth.NeedsAttention, session.Health);
            True(session.Problem != null);
        }
        for (var i = 0; i < 250 && session.Health != FolderHealth.UpToDate; i++) await Task.Delay(100);
        Equal(FolderHealth.UpToDate, session.Health);
        Equal(0, session.PendingCount);
        Equal("new", fixture.ReadBackup("item.txt"));
    }),
    ("Destination review recovery preserves external version before resync", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "source");
        await fixture.Engine.InitializeAsync();
        fixture.WriteBackup("x.txt", "cloud-version");
        await Throws(() => fixture.Engine.ResumeAsync());
        var recovery = await fixture.Engine.PreserveDestinationAndReconcileAsync();
        Equal("cloud-version", File.ReadAllText(Path.Combine(recovery, "x.txt")));
        await fixture.Engine.ResumeAsync();
        await fixture.Engine.SyncAsync();
        Equal("source", fixture.ReadBackup("x.txt"));
    }),
    ("Path traversal and nested roots are rejected", async () =>
    {
        using var fixture = new Fixture(root);
        ThrowsSync(() => PathSafety.Resolve(fixture.Profile.SourceDirectory, "../escaped.txt"));
        ThrowsSync(() => PathSafety.Resolve(fixture.Profile.SourceDirectory, "file.txt:stream"));
        ThrowsSync(() => PathSafety.Resolve(fixture.Profile.SourceDirectory, "alias.\\file.txt"));
        ThrowsSync(() => PathSafety.Validate(fixture.Profile with { BackupDirectory = fixture.Source("nested") }));
        ThrowsSync(() => PathSafety.Validate(fixture.Profile with { RecoveryDirectory = fixture.Profile.SourceDirectory }));
        await Task.CompletedTask;
    }),
    ("Source-alias directory junction is rejected as backup destination", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "keep");
        var alias = Path.Combine(fixture.Root, "alias");
        await CreateJunction(alias, fixture.Profile.SourceDirectory);
        ThrowsSync(() => PathSafety.Validate(fixture.Profile with { BackupDirectory = alias }));
        Directory.CreateDirectory(fixture.Profile.RecoveryDirectory);
        var stage = Path.Combine(fixture.Profile.RecoveryDirectory, "copy-stage-alias");
        Directory.Move(alias, stage);
        fixture.Reopen();
        True(Directory.Exists(stage));
        Equal("keep", fixture.ReadSource("x.txt"));
    }),
    ("Hardlinked destination cannot overwrite its external alias", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "first");
        await fixture.Engine.InitializeAsync();
        var alias = Path.Combine(fixture.Root, "hardlink.txt");
        True(Native.CreateHardLinkW(alias, fixture.Backup("x.txt"), IntPtr.Zero));
        fixture.Write("x.txt", "second");
        await fixture.Engine.ResumeAsync();
        await Throws(() => fixture.Engine.SyncAsync());
        Equal("first", File.ReadAllText(alias));
        Equal("first", fixture.ReadBackup("x.txt"));
    }),
    ("Corrupt state fails closed without modifying source or backup", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "keep");
        await fixture.Engine.InitializeAsync();
        fixture.Engine.Dispose();
        File.WriteAllText(Path.Combine(fixture.Profile.StateDirectory, "state.json"), "{broken");
        ThrowsSync(() => { using var unused = new BackupEngine(fixture.Profile); });
        Equal("keep", fixture.ReadSource("x.txt"));
        Equal("keep", fixture.ReadBackup("x.txt"));
    }),
    ("Only one engine can own a profile at a time", async () =>
    {
        using var fixture = new Fixture(root);
        ThrowsSync(() => { using var unused = new BackupEngine(fixture.Profile); });
        await Task.CompletedTask;
    }),
    ("Worker detects source writes and stops before restore", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("x.txt", "initial");
        await fixture.Engine.InitializeAsync();
        await using var worker = new BackupWorker(fixture.Engine);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.StatusChanged += () =>
        {
            // Observe only after a completed scan has released its exclusive write handle.
            // Polling the destination during a write tests Windows sharing, not synchronization.
            if (fixture.Engine.Status.LastScanUtc != null && fixture.ReadBackup("x.txt") == "worker-update")
                updated.TrySetResult();
        };
        await worker.StartAsync();
        fixture.Write("x.txt", "worker-update");
        await updated.Task.WaitAsync(TimeSpan.FromSeconds(12));
        await worker.StopAsync();
        Equal("worker-update", fixture.ReadBackup("x.txt"));
        await fixture.Engine.BeginRestoreAsync();
        fixture.Write("x.txt", "not-backed-up");
        await Task.Delay(1500);
        Equal("worker-update", fixture.ReadBackup("x.txt"));
    }),
    ("Integrity reports destination and history damage without changing backup state", async () =>
    {
        using var fixture = new Fixture(root);
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "d.txt" }) fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        fixture.Write("a.txt", "second");
        File.Delete(fixture.Source("b.txt"));
        await fixture.Engine.SyncAsync();
        var status = fixture.Engine.Status;
        var state = Path.Combine(fixture.Profile.StateDirectory, "state.json");
        var journal = Path.Combine(fixture.Profile.StateDirectory, "history.jsonl");
        var before = File.ReadAllText(state);
        var entries = await fixture.Engine.ReadHistoryAsync();
        var update = entries.Single(e => e.Kind == HistoryKind.Updated);
        var preserved = fixture.Engine.GetPreservedPath(update)!;
        var missing = fixture.Engine.GetPreservedPath(entries.Single(e => e.RelativePath == "d.txt"))!;
        var locked = fixture.Engine.GetPreservedPath(entries.Single(e => e.RelativePath == "c.txt"))!;
        var log = File.ReadAllText(journal);
        var stamp = File.GetLastWriteTimeUtc(fixture.Backup("a.txt"));
        fixture.WriteBackup("a.txt", "alterd");
        File.SetLastWriteTimeUtc(fixture.Backup("a.txt"), stamp);
        File.Delete(fixture.Backup("b.txt"));
        File.WriteAllText(preserved, "other");
        File.Delete(missing);
        using var busy = File.Open(fixture.Backup("c.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var held = File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var steps = new List<CopyProgress>();
        var report = await fixture.Engine.VerifyIntegrityAsync(new InlineProgress(steps.Add));
        True(report.HistoryComplete);
        Equal(4, report.DestinationCount);
        Equal(5, report.HistoryCount);
        Equal(3, report.VerifiedCount);
        Equal(2, report.MissingCount);
        Equal(2, report.ChangedCount);
        Equal(2, report.UnreadableCount);
        True(report.Problems.Contains(new("a.txt", IntegrityProblemKind.Changed, update)));
        True(report.Problems.Contains(new("b.txt", IntegrityProblemKind.Missing, null)));
        True(report.Problems.Contains(new("c.txt", IntegrityProblemKind.Unreadable, null)));
        True(steps.Select(step => step.Done).SequenceEqual(Enumerable.Range(0, 10)));
        Equal(new CopyProgress(9, 9, null), steps.Last());
        Equal(status, fixture.Engine.Status);
        Equal(before, File.ReadAllText(state));
        Equal(log, File.ReadAllText(journal));
        Equal("alterd", fixture.ReadBackup("a.txt"));
        Equal("other", File.ReadAllText(preserved));
        False(File.Exists(missing) || File.Exists(fixture.Backup("b.txt")));
    }),
    ("Integrity cancellation releases the session and missing journals stay absent", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.txt", "data");
        await fixture.Engine.InitializeAsync();
        fixture.Engine.Dispose();
        var catalog = new FolderCatalog(Path.Combine(fixture.Root, "app"));
        await using var session = new FolderSession(catalog, fixture.Profile);
        using var cancel = new CancellationTokenSource();
        var check = session.VerifyIntegrityAsync(new InlineProgress(_ => cancel.Cancel()), cancel.Token);
        try { await check; } catch (OperationCanceledException) { }
        True(check.IsCanceled);
        Equal(2, (await session.VerifyIntegrityAsync()).VerifiedCount);
        var journal = Path.Combine(fixture.Profile.StateDirectory, "history.jsonl");
        File.Delete(journal);
        var report = await session.VerifyIntegrityAsync();
        False(report.HistoryComplete);
        Equal(1, report.VerifiedCount);
        False(File.Exists(journal));
    }),
    ("Integrity flags incomplete history and checks valid versions around torn lines", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.txt", "first");
        await fixture.Engine.InitializeAsync();
        var journal = Path.Combine(fixture.Profile.StateDirectory, "history.jsonl");
        var entry = (await fixture.Engine.ReadHistoryAsync()).Single();
        var invalid = entry with { PreservedPath = "../a.txt" };
        File.AppendAllText(journal, "{broken\n" + JsonSerializer.Serialize(invalid) + "\n");
        var report = await fixture.Engine.VerifyIntegrityAsync();
        False(report.HistoryComplete);
        Equal(2, report.VerifiedCount);
        Equal(IntegrityProblemKind.Unreadable, report.Problems.Single().Kind);
    }),
    ("Integrity refuses linked copies even when their contents match", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a.txt", "data");
        await fixture.Engine.InitializeAsync();
        var entry = (await fixture.Engine.ReadHistoryAsync()).Single();
        foreach (var path in new[] { fixture.Backup("a.txt"), fixture.Engine.GetPreservedPath(entry)! })
        {
            File.Delete(path);
            if (OperatingSystem.IsWindows()) True(Native.CreateHardLinkW(path, fixture.Source("a.txt"), IntPtr.Zero));
            else File.CreateSymbolicLink(path, fixture.Source("a.txt"));
        }
        var report = await fixture.Engine.VerifyIntegrityAsync();
        Equal(2, report.UnreadableCount);
        Equal(0, report.VerifiedCount);
    }),
    ("Mass changes pause before writes, survive restore and require exact one-time approval", async () =>
    {
        using var fixture = new Fixture(root);
        for (var i = 0; i < 50; i++) fixture.Write($"{i}.txt", "original");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        for (var i = 0; i < 49; i++) fixture.Write($"{i}.txt", "updated");
        File.Delete(fixture.Source("49.txt"));
        fixture.Write("new/file.txt", "new");
        var last = fixture.Engine.LastSuccessfulScanUtc;
        await Throws(() => fixture.Engine.SyncAsync());
        Equal(BackupMode.Stopped, fixture.Engine.Status.Mode);
        Equal(last, fixture.Engine.LastSuccessfulScanUtc);
        Equal(0, fixture.Engine.Status.RetainedDeleted);
        False(Directory.Exists(fixture.Backup("new")));
        for (var i = 0; i < 50; i++) Equal("original", fixture.ReadBackup($"{i}.txt"));
        fixture.Reopen();
        var hold = fixture.Engine.Status.MassChange!;
        Equal(49, hold.Overwrites);
        Equal(1, hold.Deletions);
        Equal(50, hold.Paths.Length);
        True(hold.Paths.Contains("49.txt"));
        await Throws(() => fixture.Engine.ResumeAsync());
        await fixture.Engine.BeginRestoreAsync();
        var plan = await fixture.Engine.PrepareRestoreAsync(["0.txt"]);
        Equal(1, plan.Items.Count);
        await fixture.Engine.CompleteRestoreAsync();
        await fixture.Engine.ApproveMassChange();
        fixture.Write("0.txt", "changed"); // Same length as the approved "updated".
        await fixture.Engine.ResumeAsync();
        await Throws(() => fixture.Engine.SyncAsync());
        True(fixture.Engine.Status.MassChange!.Fingerprint != hold.Fingerprint);
        False(Directory.Exists(fixture.Backup("new")));
        Equal("original", fixture.ReadBackup("0.txt"));
        await fixture.Engine.ApproveMassChange();
        await fixture.Engine.ResumeAsync();
        Equal(50, (await fixture.Engine.SyncAsync()).Copied);
        Equal("changed", fixture.ReadBackup("0.txt"));
        Equal("original", fixture.ReadBackup("49.txt"));
        Equal(1, fixture.Engine.Status.RetainedDeleted);
        for (var i = 0; i < 49; i++) fixture.Write($"{i}.txt", "again");
        Equal(49, (await fixture.Engine.SyncAsync()).Copied);
        for (var i = 0; i < 50; i++) fixture.Write($"{i}.txt", "another");
        await Throws(() => fixture.Engine.SyncAsync());
    }),
    ("Only restoring all held changes clears a mass deletion hold", async () =>
    {
        using var f = new Fixture(root);
        var paths = Enumerable.Range(0, 50).Select(i => $"{i}.txt").ToArray();
        foreach (var path in paths) f.Write(path, "original");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        foreach (var path in paths) File.Delete(f.Source(path));
        await Throws(() => f.Engine.SyncAsync());
        Equal(50, f.Engine.Status.MassChange!.Deletions);
        await f.Engine.BeginRestoreAsync();
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareRestoreAsync(paths[..1]));
        await f.Engine.CompleteRestoreAsync();
        await Throws(() => f.Engine.ResumeAsync());
        await f.Engine.BeginRestoreAsync();
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareRestoreAsync(paths[1..]));
        await f.Engine.CompleteRestoreAsync();
        f.Reopen();
        True(f.Engine.Status.MassChange == null);
        await f.Engine.ResumeAsync();
        Equal(0, (await f.Engine.SyncAsync()).Copied);
    }),
    ("Shared sensitivity controls live sessions and a worker hold blocks resident resume", async () =>
    {
        using var fixture = new Fixture(root);
        for (var i = 0; i < 20; i++) fixture.Write($"{i}.txt", "original");
        await fixture.Engine.InitializeAsync();
        fixture.Dispose();
        var catalog = new FolderCatalog(Path.Combine(fixture.Root, "app"));
        Equal(MassChangeSensitivity.Normal, catalog.MassChangeSensitivity);
        await using var session = new FolderSession(catalog, fixture.Profile);
        catalog.MassChangeSensitivity = MassChangeSensitivity.High;
        Equal(MassChangeSensitivity.High, new FolderCatalog(catalog.AppDirectory).MassChangeSensitivity);
        for (var i = 0; i < 20; i++) File.Delete(fixture.Source($"{i}.txt"));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Changed += () => { if (session.Health == FolderHealth.NeedsAttention) paused.TrySetResult(); };
        await session.StartAsync();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(12));
        await session.ShutdownAsync();
        False(session.ShouldResume());
        Equal(20, session.MassChange!.Deletions);
        True(!string.IsNullOrEmpty(session.Problem));
        await session.ApproveMassChange();
        await session.Engine.ResumeAsync();
        Equal(20, (await session.Engine.SyncAsync()).RetainedDeleted);
        await session.Engine.SyncAsync();
        True(session.MassChange == null);
    }),
    ("Low requires half of tracked files and Off permits mass changes", async () =>
    {
        using var fixture = new Fixture(root);
        for (var i = 0; i < 402; i++) fixture.Write($"{i}.txt", "original");
        await fixture.Engine.InitializeAsync();
        fixture.Dispose();
        var catalog = new FolderCatalog(Path.Combine(fixture.Root, "app")) { MassChangeSensitivity = MassChangeSensitivity.Low };
        await using var session = new FolderSession(catalog, fixture.Profile);
        await session.Engine.ResumeAsync();
        for (var i = 0; i < 200; i++) File.Delete(fixture.Source($"{i}.txt"));
        Equal(200, (await session.Engine.SyncAsync()).RetainedDeleted);
        for (var i = 200; i < 401; i++) File.Delete(fixture.Source($"{i}.txt"));
        await Throws(() => session.Engine.SyncAsync());
        Equal(201, session.MassChange!.Deletions);
        await session.ApproveMassChange();
        catalog.MassChangeSensitivity = MassChangeSensitivity.Off;
        File.Delete(fixture.Source("401.txt"));
        await session.Engine.ResumeAsync();
        Equal(402, (await session.Engine.SyncAsync()).RetainedDeleted);
    }),
    ("Fast sync checks content when size and last write time match", async () =>
    {
        using var fixture = new Fixture(root);
        const string name = "sample.txt";
        fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        await Task.Delay(200); // Until the file times can tell a later edit apart.
        await fixture.Engine.SyncAsync();
        var path = Path.Combine(fixture.Profile.StateDirectory, "state.json");
        var record = JsonFiles.Read<BackupState>(path).Files[name];
        var time = File.GetLastWriteTimeUtc(fixture.Source(name));
        Equal(time, record.SourceStamp!.LastWriteUtc);
        Equal(File.GetLastWriteTimeUtc(fixture.Backup(name)), record.DestinationStamp!.LastWriteUtc);
        if (OperatingSystem.IsWindows())
            True(record.SourceStamp.ChangeTime > 0 && record.SourceStamp.FileId != null);
        fixture.Write(name, "other");
        File.SetLastWriteTimeUtc(fixture.Source(name), time);
        var preview = (await fixture.Engine.PreviewAsync()).Single();
        True(preview.SourceHash != preview.BackupHash);
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("other", fixture.ReadBackup(name));
        fixture.Write(name, "third");
        File.SetLastWriteTimeUtc(fixture.Source(name), time.AddMinutes(1));
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        fixture.Write(name, "longer");
        File.SetLastWriteTimeUtc(fixture.Source(name), time.AddMinutes(1));
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
    }),
    ("Cached destination cannot authorize an overwrite and full sync detects hidden edits", async () =>
    {
        using var fixture = new Fixture(root);
        const string name = "sample.txt";
        fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        await fixture.Engine.SyncAsync();
        var time = File.GetLastWriteTimeUtc(fixture.Backup(name));
        fixture.WriteBackup(name, "other");
        File.SetLastWriteTimeUtc(fixture.Backup(name), time);
        await Throws(() => fixture.Engine.SyncAsync());
        Equal(BackupMode.NeedsReview, fixture.Engine.Status.Mode);
        fixture.Write(name, "changed");
        await Throws(() => fixture.Engine.SyncAsync());
        Equal("other", fixture.ReadBackup(name));
        await Throws(() => fixture.Engine.FullSyncAsync());
        Equal(BackupMode.NeedsReview, fixture.Engine.Status.Mode);
        await fixture.Engine.PreserveDestinationAndReconcileAsync();
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("changed", fixture.ReadBackup(name));
    }),
    ("An edit right after a scan is not missed when the file times stay the same", async () =>
    {
        var now = DateTime.UtcNow;
        FileStamp At(double milliseconds) => new FileStamp(1, now) { ChangeTime = now.AddMilliseconds(-milliseconds).ToFileTimeUtc(), FileId = "1" }.Settled(now);
        False(At(0).Matches(At(0)));
        False(At(16).Matches(At(16)));
        False(At(-5000).Matches(At(-5000)));
        True(At(1000).Matches(At(1000)));

        using var fixture = new Fixture(root);
        const string name = "sample.txt";
        fixture.Write(name, "000");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        FileStamp Stamp()
        {
            using var input = File.OpenRead(fixture.Source(name));
            return FileStamp.Read(input);
        }
        var same = 0;
        for (var i = 1; i <= 60; i++)
        {
            fixture.Write(name, $"{i:000}");
            var before = Stamp();
            await fixture.Engine.SyncAsync();
            fixture.Write(name, $"{i + 500:000}");
            File.SetLastWriteTimeUtc(fixture.Source(name), before.LastWriteUtc);
            if (Stamp().Matches(before)) same++;
            await fixture.Engine.SyncAsync();
            Equal($"{i + 500:000}", fixture.ReadBackup(name));
        }
        // How often depends on the speed of the PC.
        Console.WriteLine($"     The file times stayed the same in {same} of 60 edits.");
    }),
    ("State without file stamps loads and rebuilds metadata from content", async () =>
    {
        using var fixture = new Fixture(root);
        const string name = "sample.txt";
        fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        var path = Path.Combine(fixture.Profile.StateDirectory, "state.json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var file = state["Files"]![name]!.AsObject();
        file.Remove("SourceStamp");
        file.Remove("DestinationStamp");
        File.WriteAllText(path, state.ToJsonString());
        fixture.Reopen();
        fixture.Write(name, "other");
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("other", fixture.ReadBackup(name));
        var record = JsonFiles.Read<BackupState>(path).Files[name];
        True(record.SourceStamp != null && record.DestinationStamp != null);
    }),
    ("Restart and daily scans ignore matching metadata", async () =>
    {
        using var fixture = new Fixture(root);
        const string name = "sample.txt";
        fixture.Write(name, "first");
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.ResumeAsync();
        await fixture.Engine.SyncAsync();
        var time = File.GetLastWriteTimeUtc(fixture.Source(name));
        fixture.Write(name, "other");
        File.SetLastWriteTimeUtc(fixture.Source(name), time);
        fixture.Reopen();
        await fixture.Engine.ResumeAsync();
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        fixture.Write(name, "third");
        File.SetLastWriteTimeUtc(fixture.Source(name), time);
        typeof(BackupEngine).GetField("lastFullScanUtc",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(fixture.Engine, DateTimeOffset.UtcNow.AddDays(-1));
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("third", fixture.ReadBackup(name));
    }),
    ("Takeover restores only missing files and waits for conflicts before claiming", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        var original = File.ReadAllText(marker);
        var nested = Path.Combine("d", "a");
        Directory.CreateDirectory(Path.Combine(backup, "d"));
        File.WriteAllText(Path.Combine(backup, nested), "new");
        File.WriteAllText(Path.Combine(source, "b"), "local");
        File.WriteAllText(Path.Combine(backup, "b"), "remote");
        File.WriteAllText(Path.Combine(source, "c"), "same");
        File.WriteAllText(Path.Combine(backup, "c"), "same");
        File.WriteAllText(Path.Combine(source, "extra"), "extra");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        Equal(catalog.DetectTakeover(backup), plan.Owner);
        Equal(nested, plan.ToRestore.Single());
        Equal("b", plan.Conflicts.Single());
        Equal("c", plan.Identical.Single());
        True(await catalog.ApplyTakeoverAsync(plan, true) == null);
        Equal("local", File.ReadAllText(Path.Combine(source, "b")));
        Equal("remote", File.ReadAllText(Path.Combine(backup, "b")));
        Equal("new", File.ReadAllText(Path.Combine(source, nested)));
        Equal(original, File.ReadAllText(marker));
        Equal(0, catalog.Folders.Count);
        File.Move(Path.Combine(source, "b"), Path.Combine(source, "local"));
        plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        Equal("b", plan.ToRestore.Single());
        var adopted = (await catalog.ApplyTakeoverAsync(plan, true))!;
        Equal(adopted.Id, JsonFiles.Read<BackupOwner>(marker).ProfileId);
        Equal(original, File.ReadAllText(Directory.GetFiles(adopted.RecoveryDirectory,
            PathSafety.MarkerName, SearchOption.AllDirectories).Single()));
        var reopened = new FolderCatalog(catalog.AppDirectory);
        using var engine = new BackupEngine(reopened.Folders.Single());
        True(engine.Status.Initialized);
        Equal(3, engine.Status.TrackedFiles);
        File.WriteAllText(Path.Combine(source, "c"), "edited");
        await engine.ResumeAsync();
        await engine.SyncAsync();
        Equal("edited", File.ReadAllText(Path.Combine(backup, "c")));
        Equal("extra", File.ReadAllText(Path.Combine(backup, "extra")));
    }),
    ("Takeover without restore needs matching files and skips interrupted stages", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        var stage = ".msys-backup-takeover-" + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(Path.Combine(backup, stage), "partial");
        File.WriteAllText(Path.Combine(backup, "a"), "same");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        Equal("a", plan.ToRestore.Single());
        await Throws(() => catalog.ApplyTakeoverAsync(plan, false));
        False(File.Exists(Path.Combine(source, "a")));
        File.WriteAllText(Path.Combine(source, "a"), "same");
        plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        True(await catalog.ApplyTakeoverAsync(plan, false) != null);
        Equal("a", Path.GetFileName(Directory.GetFiles(source).Single()));
        Equal("partial", File.ReadAllText(Path.Combine(backup, stage)));
        ThrowsSync(() => catalog.DetectTakeover(backup));
    }),
    ("Takeover rejects stale files, changed markers and a registered owner at another path", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        var original = File.ReadAllText(marker);
        var file = Path.Combine(backup, "a");
        File.WriteAllText(file, "one");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        File.WriteAllText(file, "two");
        await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
        File.WriteAllText(file, "one");
        File.AppendAllText(marker, " ");
        await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
        File.WriteAllText(marker, original);
        var area = Path.GetDirectoryName(source)!;
        catalog.Add(catalog.Propose(Path.Combine(area, "x"), Path.Combine(area, "y"), new()) with { Id = plan.Owner.ProfileId });
        await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
        await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
        False(File.Exists(Path.Combine(source, "a")));
        Equal(original, File.ReadAllText(marker));
    }),
    ("Takeover refuses missing or malformed ownership and linked files", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        var original = File.ReadAllText(marker);
        File.Delete(marker);
        True(catalog.DetectTakeover(backup) == null);
        await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
        File.WriteAllText(marker, "{}");
        await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(marker, original);
        File.CreateSymbolicLink(Path.Combine(backup, "a"), marker);
        await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
    }),
    ("Takeover stops on incomplete scans and can retry with an empty source", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        var original = File.ReadAllText(marker);
        var file = Path.Combine(backup, "a");
        File.WriteAllText(file, "keep");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
            await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
        }
        Equal(original, File.ReadAllText(marker));
        False(File.Exists(Path.Combine(source, "a")));
        var adopted = (await catalog.ApplyTakeoverAsync(plan, true))!;
        Equal("keep", File.ReadAllText(Path.Combine(source, "a")));
        using var engine = new BackupEngine(adopted);
        var report = await engine.VerifyIntegrityAsync();
        True(report.HistoryComplete);
        Equal(1, report.HistoryCount);
        Equal(0, report.Problems.Count);
    }),
    ("Diff numbers changes across encodings and repeated lines", async () =>
    {
        using var fixture = new Fixture(root);
        var past = fixture.Source("a");
        var current = fixture.Source("b");
        File.WriteAllText(past, "日本語\r\nx\r\ny\r\nx\r\n", new UTF8Encoding(false));
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode,
            CodePagesEncodingProvider.Instance.GetEncoding(932)! })
        {
            File.WriteAllText(current, "日本語\nz\ny\nx", encoding);
            var diff = await FileDiff.CompareAsync(past, current);
            Equal(true, diff.Past.EndsWithNewline);
            Equal(false, diff.Current.EndsWithNewline);
            True(diff.Lines.SequenceEqual(new DiffLine[]
            {
                new(DiffLineKind.Unchanged, 1, 1, "日本語"),
                new(DiffLineKind.Removed, 2, null, "x"),
                new(DiffLineKind.Added, null, 2, "z"),
                new(DiffLineKind.Unchanged, 3, 3, "y"),
                new(DiffLineKind.Unchanged, 4, 4, "x")
            }));
        }
        fixture.Write("a", "a\nb\na\nc");
        fixture.Write("b", "b\na\nd");
        var lines = (await FileDiff.CompareAsync(past, current)).Lines;
        Equal(5, lines.Count);
        Equal(new DiffLine(DiffLineKind.Unchanged, 3, 2, "a"), lines[2]);
        fixture.Write("a", "");
        Equal(3, (await FileDiff.CompareAsync(past, current)).Lines.Count);
        Equal(3, (await FileDiff.CompareAsync(current, past)).Lines.Count);
        Equal(0, (await FileDiff.CompareAsync(past, past)).Lines.Count);
    }),
    ("Diff reports metadata for binary and oversized files", async () =>
    {
        using var fixture = new Fixture(root);
        var past = fixture.Source("a");
        var current = fixture.Source("b");
        fixture.Write("a", "a\0b");
        fixture.Write("b", new string('x', 2 * 1024 * 1024 + 1));
        var diff = await FileDiff.CompareAsync(past, current);
        Equal(0, diff.Lines.Count);
        Equal(new DiffFile(3, FileInventory.HashIfExists(past)!, File.GetLastWriteTimeUtc(past), DiffFileKind.Binary, null), diff.Past);
        Equal(new DiffFile(2097153, FileInventory.HashIfExists(current)!, File.GetLastWriteTimeUtc(current), DiffFileKind.TooLarge, null), diff.Current);
        fixture.Write("a", new string('\n', 20000));
        fixture.Write("b", new string('\n', 20001));
        diff = await FileDiff.CompareAsync(past, current);
        Equal(DiffFileKind.Text, diff.Past.Kind);
        Equal(DiffFileKind.TooLarge, diff.Current.Kind);
        Equal(0, diff.Lines.Count);
    }),
    ("Viewer gets isolated read-only copies and links are refused", async () =>
    {
        using var fixture = new Fixture(root);
        fixture.Write("a", "old");
        fixture.Write("b", "new");
        var past = fixture.Source("a");
        var current = fixture.Source("b");
        var pair = await DiffCopies.CreateAsync(past, current);
        using (pair)
        {
            True(new FileInfo(pair.PastPath).IsReadOnly && new FileInfo(pair.CurrentPath).IsReadOnly);
            False(new FileInfo(past).IsReadOnly || new FileInfo(current).IsReadOnly);
            fixture.Write("b", "later");
            Equal("old", File.ReadAllText(pair.PastPath));
            Equal("new", File.ReadAllText(pair.CurrentPath));
        }
        False(Directory.Exists(Path.GetDirectoryName(pair.PastPath)));
        Equal("old", fixture.ReadSource("a"));
        Equal("later", fixture.ReadSource("b"));
        if (!OperatingSystem.IsWindows())
        {
            var link = fixture.Source("link");
            File.CreateSymbolicLink(link, past);
            await Throws(() => FileDiff.CompareAsync(link, current));
            await Throws(() => DiffCopies.CreateAsync(current, link));
        }
    }),
    ("Shared source allows only exact matches and disjoint destinations", async () =>
    {
        var area = Path.Combine(root, "pairs");
        string At(string path) => Path.Combine(area, path);
        var catalog = new FolderCatalog(At("app"));
        var filter = new FileFilter { Mode = FilterMode.Only, Extensions = [".txt"] };
        var first = catalog.Propose(At("a/src"), At("b/out"), filter);
        catalog.Add(first);
        await using var session = new FolderSession(catalog, first);
        Equal("src", session.Name);
        var stale = catalog.Propose(At("a/src/."), At("c/out"), filter);
        var second = catalog.ProposeDestination(first.Id, At("c/out"));
        True(second.Filter.Includes("a.txt") && !second.Filter.Includes("a.bin"));
        ThrowsSync(() => catalog.Add(second with { StateDirectory = first.StateDirectory }));
        ThrowsSync(() => catalog.Add(second with { RecoveryDirectory = first.RecoveryDirectory }));
        catalog.Add(second);
        ThrowsSync(() => catalog.Add(stale));
        True(session.Name.Contains(first.BackupDirectory));
        True(catalog.DisplayName(second).Contains(second.BackupDirectory));
        foreach (var path in new[] { "a", "a/src/sub", "b", "b/out", "b/out/sub", "c/out" })
            ThrowsSync(() => catalog.Propose(At(path), At("z"), filter));
        foreach (var path in new[] { "a", "a/src", "a/src/sub", "b", "b/out", "b/out/sub", "c", "c/out", "c/out/sub" })
            ThrowsSync(() => catalog.Propose(At("z"), At(path), filter));
        ThrowsSync(() => catalog.ProposeDestination(first.Id, first.BackupDirectory));
        ThrowsSync(() => catalog.Update(second with { BackupDirectory = first.BackupDirectory }));
        ThrowsSync(() => catalog.Update(second with { RecoveryDirectory = first.RecoveryDirectory }));
        catalog.Remove(second.Id);
        Equal("src", session.Name);
        ThrowsSync(() => catalog.ProposeDestination(second.Id, At("z")));
        var other = catalog.Propose(At("d/src"), At("d/out"), filter);
        catalog.Add(other);
        True(session.Name != catalog.DisplayName(other));
    }),
    ("Shared copies keep independent filters, resume, history and recovery across re-add", async () =>
    {
        var area = Path.Combine(root, "copies");
        var source = Directory.CreateDirectory(Path.Combine(area, "src")).FullName;
        var path = Path.Combine(source, "a.txt");
        File.WriteAllText(path, "one");
        File.WriteAllText(Path.Combine(source, "b.bin"), "two");
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var first = catalog.Propose(source, Path.Combine(area, "x"), new FileFilter());
        catalog.Add(first);
        var second = catalog.ProposeDestination(first.Id, Path.Combine(area, "y"),
            new FileFilter { Mode = FilterMode.Only, Extensions = [".txt"] });
        True(first.Id != second.Id && first.StateDirectory != second.StateDirectory
            && first.RecoveryDirectory != second.RecoveryDirectory);
        // Legacy profiles can have storage outside the standard per-ID directory.
        second = second with { StateDirectory = Path.Combine(area, "s"), RecoveryDirectory = Path.Combine(area, "r") };
        catalog.Add(second);
        await using var a = new FolderSession(catalog, first);
        await a.Engine.InitializeAsync();
        await using (var b = new FolderSession(catalog, second))
        {
            await b.Engine.InitializeAsync();
            True(File.Exists(Path.Combine(first.BackupDirectory, "b.bin")));
            False(File.Exists(Path.Combine(second.BackupDirectory, "b.bin")));
            Directory.CreateDirectory(Path.GetDirectoryName(catalog.ResumePath(second.Id))!);
            ResidentPreferences.Save(catalog.ResumePath(second.Id), second.Id, true);
            False(a.ShouldResume());
            True(b.ShouldResume());
            File.WriteAllText(path, "changed");
            await b.Engine.ResumeAsync();
            Equal(1, (await b.Engine.SyncAsync()).Copied);
            Equal("one", File.ReadAllText(Path.Combine(first.BackupDirectory, "a.txt")));
            Equal(1, (await a.Engine.ReadHistoryAsync("a.txt")).Count);
            Equal(2, (await b.Engine.ReadHistoryAsync("a.txt")).Count);
            Equal(1, (await a.Engine.PreviewRetentionAsync(new(null, 0))).DeleteCount);
            Equal(2, (await b.Engine.PreviewRetentionAsync(new(null, 0))).DeleteCount);
        }
        catalog.Remove(second.Id);
        catalog = new FolderCatalog(catalog.AppDirectory);
        var again = catalog.ProposeDestination(first.Id, second.BackupDirectory, second.Filter);
        Equal(second.Id, again.Id);
        catalog.Add(again);
        await using var reopened = new FolderSession(catalog, again);
        True(reopened.ShouldResume());
        var update = (await reopened.Engine.ReadHistoryAsync()).Single(e => e.Kind == HistoryKind.Updated);
        Equal("one", File.ReadAllText(reopened.Engine.GetPreservedPath(update)!));
        await a.Engine.ResumeAsync();
        Equal(1, (await a.Engine.SyncAsync()).Copied);
        Equal("changed", File.ReadAllText(Path.Combine(first.BackupDirectory, "a.txt")));
    }),
    ("Shared source keeps mass change approvals specific to the destination", async () =>
    {
        var area = Path.Combine(root, "holds");
        var source = Directory.CreateDirectory(Path.Combine(area, "src")).FullName;
        for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(source, $"{i}.txt"), "old");
        var catalog = new FolderCatalog(Path.Combine(area, "app")) { MassChangeSensitivity = MassChangeSensitivity.High };
        var first = catalog.Propose(source, Path.Combine(area, "x"), new FileFilter());
        catalog.Add(first);
        var second = catalog.ProposeDestination(first.Id, Path.Combine(area, "y"));
        catalog.Add(second);
        await using var a = new FolderSession(catalog, first);
        await using var b = new FolderSession(catalog, second);
        await a.Engine.InitializeAsync();
        await b.Engine.InitializeAsync();
        foreach (var path in Directory.GetFiles(source)) File.WriteAllText(path, "new");
        await a.Engine.ResumeAsync();
        await b.Engine.ResumeAsync();
        await Throws(() => a.Engine.SyncAsync());
        await Throws(() => b.Engine.SyncAsync());
        await a.ApproveMassChange();
        await a.Engine.ResumeAsync();
        Equal(20, (await a.Engine.SyncAsync()).Copied);
        Equal(20, b.MassChange!.Overwrites);
        Equal("old", File.ReadAllText(Path.Combine(second.BackupDirectory, "0.txt")));
    }),
    ("MCP permissions persist, filter tools and reject stale calls", async () =>
    {
        var catalog = new FolderCatalog(Path.Combine(root, "mc"));
        Equal(McpPermission.ReadOnly, catalog.McpPermission);
        var server = new McpServer(c => c.RunAsync(catalog));
        async Task<JsonElement> Rpc(string method, object? parameters = null)
        {
            var output = new StringWriter();
            var input = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            await server.RunAsync(new StringReader(input), output);
            return JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("result");
        }
        Equal(McpServer.ProtocolVersion, (await Rpc("initialize")).GetProperty("protocolVersion").GetString());
        foreach (var level in new[] { McpPermission.Execute, McpPermission.Write, McpPermission.ReadOnly })
        {
            catalog.McpPermission = level;
            Equal(level, new FolderCatalog(catalog.AppDirectory).McpPermission);
            var names = (await Rpc("tools/list")).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            Equal(level == McpPermission.Execute, names.Contains("restore"));
            Equal(level >= McpPermission.Write, names.Contains("backup"));
            True(names.Contains("read") && names.Contains("history") && names.Contains("diff") && names.Contains("status"));
            False(names.Contains("snapshot"));
        }
        var denied = await Rpc("tools/call", new { name = "backup", arguments = new { folder = "x" } });
        True(denied.GetProperty("isError").GetBoolean());
        Equal(L.T("このツールは許可されていません。"), denied.GetProperty("content")[0].GetProperty("text").GetString());
        ThrowsSync(() => catalog.McpPermission = (McpPermission)99);
    }),
    ("Pipe uses the live session, restores with recovery and falls back when closed", async () =>
    {
        var area = Path.Combine(root, "pc");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var profile = catalog.Propose(source, Path.Combine(area, "b"), new FileFilter());
        catalog.Add(profile);
        var path = Path.Combine(source, "a.txt");
        File.WriteAllText(path, "first");
        Task<JsonElement> Send(string name, string? version = null, bool yes = false, bool mcp = false) =>
            CommandPipe.SendAsync(catalog.AppDirectory, new BackupCommand(name, profile.Id, version, yes, mcp));
        await using (var session = new FolderSession(catalog, profile))
        {
            await session.Engine.InitializeAsync();
            await using var pipe = new CommandPipe(catalog.AppDirectory, c => c.RunAsync(catalog, [session]));
            var version = (await Send("history"))[0].GetProperty("PreservedPath").GetString();
            Equal("first", (await Send("read", version, mcp: true)).GetProperty("text").GetString());
            File.WriteAllText(path, "next");
            True((await Send("diff", version)).GetProperty("Lines").GetArrayLength() > 0);
            await Throws(() => Send("backup", mcp: true));
            catalog.McpPermission = McpPermission.Write;
            Equal(1, (await Send("backup", mcp: true)).GetProperty("Copied").GetInt32());
            await Throws(() => Send("restore", version));
            await Throws(() => Send("restore", version, true, true));
            Equal("next", File.ReadAllText(path));
            catalog.McpPermission = McpPermission.Execute;
            var result = await Send("restore", version, true, true);
            Equal("first", File.ReadAllText(path));
            Equal("next", File.ReadAllText(Path.Combine(result.GetProperty("OriginalDirectory").GetString()!, "a.txt")));
            Equal(BackupMode.Stopped, session.Engine.Status.Mode);
        }
        Equal(1, (await Send("status")).GetArrayLength());
        await Send("resume");
        await using (var session = new FolderSession(catalog, profile)) True(session.ShouldResume());
        await Send("pause");
        await using var paused = new FolderSession(catalog, profile);
        False(paused.ShouldResume());
    }),
    ("MCP reads only tracked, intact, bounded history text", async () =>
    {
        var area = Path.Combine(root, "mr");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var profile = catalog.Propose(source, Path.Combine(area, "b"), new FileFilter());
        catalog.Add(profile);
        File.WriteAllText(Path.Combine(source, "a.txt"), "text");
        File.WriteAllText(Path.Combine(source, "b.txt"), new string('x', 256 * 1024 + 1));
        File.WriteAllBytes(Path.Combine(source, "c.bin"), [0, 1]);
        await using var session = new FolderSession(catalog, profile);
        await session.Engine.InitializeAsync();
        var entries = (await session.Engine.ReadHistoryAsync()).ToDictionary(e => e.RelativePath);
        Task<JsonElement> Read(string? version) => new BackupCommand("read", profile.Id, version, Mcp: true).RunAsync(catalog, [session]);
        await Throws(() => Read("../a.txt"));
        await Throws(() => Read(entries["b.txt"].PreservedPath));
        await Throws(() => Read(entries["c.bin"].PreservedPath));
        var a = entries["a.txt"];
        var past = session.Engine.GetPreservedPath(a)!;
        File.WriteAllText(past, "changed");
        await Throws(() => Read(a.PreservedPath));
        var extra = Path.Combine(Path.GetDirectoryName(past)!, "x.txt");
        File.WriteAllText(extra, "text");
        var fake = a with { RelativePath = "x.txt", PreservedPath = Path.GetRelativePath(profile.RecoveryDirectory, extra) };
        File.AppendAllText(Path.Combine(profile.StateDirectory, "history.jsonl"), JsonSerializer.Serialize(fake) + "\n");
        await Throws(() => Read(fake.PreservedPath));
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(past);
            File.CreateSymbolicLink(past, extra);
            await Throws(() => Read(a.PreservedPath));
        }
    }),
    ("Commands cannot clear a mass change hold or destination review", async () =>
    {
        foreach (var mass in new[] { false, true })
        {
            var area = Path.Combine(root, mass ? "mh" : "dr");
            var catalog = new FolderCatalog(Path.Combine(area, "a")) { MassChangeSensitivity = MassChangeSensitivity.High };
            var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
            var profile = catalog.Propose(source, Path.Combine(area, "b"), new FileFilter());
            catalog.Add(profile);
            for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(source, i + ".txt"), "old");
            await using var session = new FolderSession(catalog, profile);
            await session.Engine.InitializeAsync();
            var version = (await session.Engine.ReadHistoryAsync())[0].PreservedPath;
            for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(source, i + ".txt"), "new");
            var target = Path.Combine(profile.BackupDirectory, "0.txt");
            if (!mass) File.WriteAllText(target, "external");
            foreach (var name in new[] { "backup", "resume", "restore", "backup" })
                await Throws(() => new BackupCommand(name, profile.Id, version, true).RunAsync(catalog, [session]));
            if (mass) True(session.MassChange != null);
            else Equal(BackupMode.NeedsReview, session.Engine.Status.Mode);
            Equal(mass ? "old" : "external", File.ReadAllText(target));
        }
    }),
    ("Snapshots filter and deduplicate files, and collect only unshared blobs", async () =>
    {
        using var f = new Fixture(root);
        f.Configure(new FileFilter { Mode = FilterMode.Only, Extensions = [".txt"] });
        f.Write("a.txt", "same");
        f.Write("b.txt", "same");
        f.Write("c.tmp", "skip");
        using (File.Open(f.Source("b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Throws(() => f.Engine.CreateSnapshotAsync());
        Equal(0, (await f.Engine.ListSnapshotsAsync()).Count);
        var first = await f.Engine.CreateSnapshotAsync();
        Equal(2, first.Files.Count);
        var blobs = Path.Combine(f.Engine.SnapshotDirectory, "blobs");
        Equal(first.Files[0].Hash, Path.GetFileName(Directory.GetFiles(blobs).Single()));
        f.Write("a.txt", "different");
        var second = await f.Engine.CreateSnapshotAsync();
        f.Reopen();
        Equal(2, (await f.Engine.ListSnapshotsAsync()).Count);
        Equal(2, Directory.GetFiles(blobs).Length);
        await f.Engine.DeleteSnapshotAsync(second.Id);
        Equal(first.Files[0].Hash, Path.GetFileName(Directory.GetFiles(blobs).Single()));
        await f.Engine.DeleteSnapshotAsync(first.Id);
        Equal(0, Directory.GetFiles(blobs).Length);
    }),
    ("Snapshot preview verifies selected data and restore preserves originals and unrelated files", async () =>
    {
        using var f = new Fixture(root);
        var nested = Path.Combine("d", "b");
        f.Write("a", "first");
        f.Write(nested, "second");
        await f.Engine.InitializeAsync();
        var snapshot = await f.Engine.CreateSnapshotAsync();
        f.Write("a", "current");
        f.Write("extra", "keep");
        File.Delete(f.Source(nested));
        await f.Engine.BeginRestoreAsync();
        await Throws(() => f.Engine.PrepareSnapshotRestoreAsync(snapshot.Id, ["extra"]));
        var plan = await f.Engine.PrepareSnapshotRestoreAsync(snapshot.Id, ["a"]);
        Equal(1, plan.Items.Count);
        Equal("current", f.ReadSource("a"));
        var receipt = await f.Engine.ApplyRestoreAsync(plan);
        Equal("current", File.ReadAllText(Path.Combine(receipt.OriginalDirectory, "a")));
        Equal("first", f.ReadSource("a"));
        False(File.Exists(f.Source(nested)));
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareSnapshotRestoreAsync(snapshot.Id));
        Equal("second", f.ReadSource(nested));
        Equal("keep", f.ReadSource("extra"));
        var blob = Path.Combine(f.Engine.SnapshotDirectory, "blobs", snapshot.Files[0].Hash);
        File.WriteAllText(blob, "damaged");
        await Throws(() => f.Engine.PrepareSnapshotRestoreAsync(snapshot.Id));
        await Throws(() => f.Engine.CreateSnapshotAsync());
    }),
    ("Snapshot deletion refuses an incomplete reference scan", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "keep");
        var first = await f.Engine.CreateSnapshotAsync();
        var second = await f.Engine.CreateSnapshotAsync();
        var manifests = Path.Combine(f.Engine.SnapshotDirectory, "manifests");
        File.AppendAllText(Path.Combine(manifests, second.Id + ".json"), " ");
        await Throws(() => f.Engine.DeleteSnapshotAsync(first.Id));
        Equal(2, Directory.GetFiles(manifests).Length);
        Equal(1, Directory.GetFiles(Path.Combine(f.Engine.SnapshotDirectory, "blobs")).Length);
    }),
    ("Snapshot locations persist per folder and reject overlapping roots and links", async () =>
    {
        var area = Path.Combine(root, "snap");
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var profile = catalog.Propose(source, Path.Combine(area, "b"), new FileFilter());
        catalog.Add(profile);
        var location = Path.Combine(area, "store");
        await using var session = new FolderSession(catalog, profile);
        True(PathSafety.Within(session.Engine.SnapshotDirectory, catalog.AppDirectory));
        foreach (var path in new[] { source, profile.BackupDirectory, profile.RecoveryDirectory, profile.StateDirectory, area })
            await Throws(() => session.ChangeSnapshotLocationAsync(path));
        await session.ChangeSnapshotLocationAsync(location);
        Equal(location, new FolderCatalog(catalog.AppDirectory).Folders.Single().SnapshotLocation);
        ThrowsSync(() => catalog.Propose(Path.Combine(location, "s"), Path.Combine(area, "other"), new FileFilter()));
        var saved = await session.Engine.CreateSnapshotAsync();
        await session.ChangeSnapshotLocationAsync(null);
        Equal(0, (await session.Engine.ListSnapshotsAsync()).Count);
        await session.ChangeSnapshotLocationAsync(location);
        Equal(saved.Id, (await session.Engine.ListSnapshotsAsync()).Single().Id);
        if (!OperatingSystem.IsWindows())
        {
            var link = Directory.CreateSymbolicLink(Path.Combine(area, "link"), location);
            await Throws(() => session.ChangeSnapshotLocationAsync(link.FullName));
        }
    }),
    ("Retention leaves snapshots intact and collection rejects linked blobs", async () =>
    {
        var area = Path.Combine(root, "gc");
        var catalog = new FolderCatalog(Path.Combine(area, "app"));
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var profile = catalog.Propose(source, Path.Combine(area, "b"), new FileFilter());
        catalog.Add(profile);
        File.WriteAllText(Path.Combine(source, "a"), "keep");
        FolderSnapshot saved;
        await using (var session = new FolderSession(catalog, profile))
        {
            saved = await session.Engine.CreateSnapshotAsync();
            catalog.SetRetention(new RetentionSettings(null, 0));
        }
        await using var reopened = new FolderSession(catalog, profile);
        Equal(saved.Id, (await reopened.Engine.ListSnapshotsAsync()).Single().Id);
        var blob = Path.Combine(reopened.Engine.SnapshotDirectory, "blobs", saved.Files.Single().Hash);
        Equal("keep", File.ReadAllText(blob));
        if (!OperatingSystem.IsWindows())
        {
            var external = Path.Combine(area, "outside");
            File.Move(blob, external);
            File.CreateSymbolicLink(blob, external);
            await Throws(() => reopened.Engine.DeleteSnapshotAsync(saved.Id));
            Equal("keep", File.ReadAllText(external));
            Equal(saved.Id, (await reopened.Engine.ListSnapshotsAsync()).Single().Id);
        }
    }),
    ("Stage cleanup protects legacy active and removed roots and rejects new overlaps", async () =>
    {
        var area = Path.Combine(root, "st");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Path.Combine(area, "s"), Path.Combine(area, "b"), new());
        catalog.Add(p);
        string Stage() => Path.Combine(p.RecoveryDirectory, "copy-stage-20200101-000000-" + Guid.NewGuid().ToString("N"));
        var active = Path.Combine(Stage(), "x");
        var removed = Stage();
        var malformed = Path.Combine(p.RecoveryDirectory, "copy-stage-old");
        foreach (var path in new[] { active, removed, malformed })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(path).FullName, "f"), "keep");
        ThrowsSync(() => catalog.Propose(active, Path.Combine(area, "c"), new()));
        ThrowsSync(() => catalog.ProposeDestination(p.Id, removed));
        var old = new FolderCatalog(Path.Combine(area, "o"));
        var a = old.Propose(active, Path.Combine(area, "c"), new());
        var b = old.Propose(Path.Combine(area, "d"), removed, new());
        JsonFiles.Write(Path.Combine(catalog.AppDirectory, "folders.json"), new CatalogData { Folders = [p, a], Removed = [b] });
        await using var session = new FolderSession(new FolderCatalog(catalog.AppDirectory), p);
        True(session.LoadError == null);
        foreach (var path in new[] { active, removed, malformed }) Equal("keep", File.ReadAllText(Path.Combine(path, "f")));
    }),
    ("Sibling restore holds live and standalone copies without changing resume intent", async () =>
    {
        var area = Path.Combine(root, "sh");
        var catalog = new FolderCatalog(Path.Combine(area, "a")) { McpPermission = McpPermission.Write };
        var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
        var first = catalog.Propose(source, Path.Combine(area, "b"), new());
        catalog.Add(first);
        var second = catalog.ProposeDestination(first.Id, Path.Combine(area, "c")) with { QuietSeconds = 1 };
        catalog.Add(second);
        var path = Path.Combine(source, "x");
        File.WriteAllText(path, "before");
        await using (var a = new FolderSession(catalog, first))
        await using (var b = new FolderSession(catalog, second))
        {
            await a.Engine.InitializeAsync();
            await b.Engine.InitializeAsync();
            await b.StartAsync();
            await a.BeginRestoreAsync();
            File.WriteAllText(path, "after");
            await Throws(() => new BackupCommand("backup", second.Id, Mcp: true).RunAsync(catalog, [a, b]));
            Equal("before", File.ReadAllText(Path.Combine(second.BackupDirectory, "x")));
            True(b.IsRunning);
        }
        await Throws(() => new BackupCommand("backup", second.Id).RunAsync(new FolderCatalog(catalog.AppDirectory)));
        await using var reopened = new FolderSession(catalog, first);
        await using var sibling = new FolderSession(catalog, second);
        True(sibling.ShouldResume());
        await sibling.StartAsync();
        for (var i = 0; i < 100 && sibling.Problem == null; i++) await Task.Delay(50);
        True(sibling.Problem != null && sibling.IsRunning);
        await reopened.Engine.CompleteRestoreAsync();
        for (var i = 0; i < 150 && sibling.Status!.LastScanUtc == null; i++) await Task.Delay(50);
        True(sibling.Status!.LastScanUtc != null);
        Equal("after", File.ReadAllText(Path.Combine(second.BackupDirectory, "x")));
    }),
    ("Reconcile preserves an untracked conflict pending since initialization", async () =>
    {
        using var f = new Fixture(root);
        f.Write("x", "new");
        f.WriteBackup("x", "old");
        using (File.Open(f.Backup("x"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await f.Engine.InitializeAsync();
        Equal(1, f.Engine.PendingCount);
        await f.Engine.ResumeAsync();
        await Throws(() => f.Engine.SyncAsync());
        Equal(BackupMode.NeedsReview, f.Engine.Status.Mode);
        var saved = await f.Engine.PreserveDestinationAndReconcileAsync();
        Equal("old", File.ReadAllText(Path.Combine(saved, "x")));
        await f.Engine.ResumeAsync();
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("new", f.ReadBackup("x"));
    }),
    ("Unsupported final names still compare SUBST ancestors and missing suffixes", () =>
    {
        using var f = new Fixture(root);
        string Target(string drive) => drive == "Z:" ? @"\??\" + f.Source("nested") : @"\Device\Virtual";
        True(PathSafety.WithinWithoutFinalNames(@"Z:\missing", f.Profile.SourceDirectory, Target));
        False(PathSafety.WithinWithoutFinalNames(@"Z:\missing", f.Profile.BackupDirectory, Target));
        return Task.CompletedTask;
    }),
    ("SUBST aliases share restore holds and protect recovery descendants", async () =>
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(root);
        var drive = Enumerable.Range('D', 23).Select(c => $"{(char)c}:")
            .First(d => !Directory.GetLogicalDrives().Contains(d + @"\"));
        void Subst(string arg)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe")
                { UseShellExecute = false, ArgumentList = { drive, arg } })!;
            process.WaitForExit();
            Equal(0, process.ExitCode);
        }
        Subst(f.Root);
        try
        {
            f.Write("x", "old");
            await f.Engine.InitializeAsync();
            var alias = drive + @"\source";
            var catalog = new FolderCatalog(Path.Combine(f.Root, "app"));
            catalog.Add(f.Profile);
            var second = catalog.Propose(alias, Path.Combine(f.Root, "second"), new());
            catalog.Add(second);
            using var sibling = new BackupEngine(second);
            await sibling.InitializeAsync();
            await sibling.ResumeAsync();
            await f.Engine.BeginRestoreAsync();
            await Throws(() => sibling.SyncAsync());
            var nested = Directory.CreateDirectory(drive + @"\recovery\nested").FullName;
            True(PathSafety.Within(nested, f.Profile.RecoveryDirectory));
            ThrowsSync(() => catalog.Propose(nested, Path.Combine(f.Root, "third"), new()));
        }
        finally { Subst("/D"); }
    }),
    ("Interrupted new restore and racing creation never publish partial bytes", () =>
    {
        using var f = new Fixture(root);
        var source = f.Profile.SourceDirectory;
        using var broken = new InterruptedStream();
        ThrowsSync(() => FolderCatalog.PublishMissing(broken, source, "x", "unused"));
        False(File.Exists(f.Source("x")));
        Equal(0, FileInventory.Read(source).Files.Count);
        f.Write("x", "created meanwhile");
        using var input = new MemoryStream([1, 2, 3]);
        ThrowsSync(() => FolderCatalog.PublishMissing(input, source, "x", FileInventory.Hash(input)));
        Equal("created meanwhile", f.ReadSource("x"));
        False(Directory.EnumerateFiles(source, ".msys-backup-takeover-*.tmp").Any());
        string? replacement = null;
        var undone = false;
        ThrowsSync(() => FolderCatalog.PublishMissing(input, source, "y", FileInventory.Hash(input), (stage, _) =>
        {
            replacement = f.Source(stage);
            File.Move(replacement, f.Source("moved"));
            File.WriteAllText(replacement, "unrelated");
            return () => undone = true;
        }));
        True(undone);
        Equal("unrelated", File.ReadAllText(replacement!));
        False(File.Exists(f.Source("y")));
        return Task.CompletedTask;
    }),
    ("Partial restore survives restart and another success until specifically confirmed", async () =>
    {
        using var f = new Fixture(root);
        foreach (var file in new[] { "a", "b", "d" }) f.Write(file, "old");
        await f.Engine.InitializeAsync();
        await f.Engine.BeginRestoreAsync();
        foreach (var file in new[] { "a", "b", "d" }) File.Delete(f.Source(file));
        var plan = await f.Engine.PrepareRestoreAsync(["a", "b"]);
        using (File.Open(Path.Combine(f.Profile.StateDirectory, "history.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Throws(() => f.Engine.ApplyRestoreAsync(plan));
        Equal("old", f.ReadSource("a"));
        False(File.Exists(f.Source("b")));
        f.Reopen();
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareRestoreAsync(["d"]));
        var pending = f.Engine.Status.PendingRestores.Single();
        Equal(plan.Id, pending.PlanId);
        Equal(1, pending.Applied);
        Equal(2, pending.Total);
        await Throws(() => f.Engine.ConfirmPartialRestoreAsync(pending with { Applied = 0 }));
        await Throws(() => f.Engine.CompleteRestoreAsync());
        await Throws(() => f.Engine.PreserveDestinationAndReconcileAsync());
        Equal(BackupMode.Restoring, f.Engine.Status.Mode);
        await f.Engine.ConfirmPartialRestoreAsync(pending);
        await f.Engine.CompleteRestoreAsync();
    }),
    ("Takeover respects sibling restore and leaves durable hold on failure after publication", async () =>
    {
        var (catalog, source, backup, _) = TakeoverFolders(root);
        var p = catalog.Propose(source, backup + "2", new());
        catalog.Add(p);
        File.WriteAllText(Path.Combine(source, "existing"), "same");
        File.WriteAllText(Path.Combine(backup, "missing"), "safe");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        await using (var session = new FolderSession(catalog, p))
        {
            await session.Engine.InitializeAsync();
            await session.BeginRestoreAsync();
            await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
            False(File.Exists(Path.Combine(source, "missing")));
            await session.Engine.CompleteRestoreAsync();
            Directory.CreateDirectory(Path.Combine(plan.Profile.StateDirectory, "history.jsonl"));
            await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
            Equal("safe", File.ReadAllText(Path.Combine(source, "missing")));
        }
        catalog = new FolderCatalog(catalog.AppDirectory);
        await using var reopened = new FolderSession(catalog, p);
        await reopened.Engine.ResumeAsync();
        await Throws(() => reopened.Engine.SyncAsync());
        False(File.Exists(Path.Combine(p.BackupDirectory, "missing")));
        catalog.ConfirmPartialTakeover(catalog.PendingTakeovers.Single());
        Equal(1, (await reopened.Engine.SyncAsync()).Copied);
    }),
    ("Removing a restoring folder is refused even after session disposal", async () =>
    {
        using var f = new Fixture(root);
        var catalog = new FolderCatalog(Path.Combine(f.Root, "app"));
        catalog.Add(f.Profile);
        f.Write("x", "old");
        await f.Engine.InitializeAsync();
        await f.Engine.BeginRestoreAsync();
        ThrowsSync(() => catalog.EnsureCanRemove(f.Profile.Id));
        f.Engine.Dispose();
        ThrowsSync(() => catalog.Remove(f.Profile.Id));
        ThrowsSync(() => catalog.Remove(f.Profile.Id, forget: true));
        Equal(f.Profile.Id, catalog.Folders.Single().Id);
    }),
    ("Excluded records do not dilute mass changes", async () =>
    {
        using var f = new Fixture(root);
        for (var i = 0; i < 200; i++) f.Write(i + (i < 50 ? ".txt" : ".skip"), "old");
        await f.Engine.InitializeAsync();
        f.Configure(new() { Mode = FilterMode.Exclude, Extensions = [".skip"] });
        await f.Engine.ResumeAsync();
        for (var i = 0; i < 50; i++) f.Write(i + ".txt", "new");
        await Throws(() => f.Engine.SyncAsync());
        Equal(50, f.Engine.Status.MassChange!.Tracked);
        Equal("old", f.ReadBackup("0.txt"));
    }),
    ("Read-only MCP history, read and diff leave missing journal absent", async () =>
    {
        using var f = new Fixture(root);
        var catalog = new FolderCatalog(Path.Combine(f.Root, "app"));
        catalog.Add(f.Profile);
        f.Write("x.txt", "old");
        await f.Engine.InitializeAsync();
        var version = (await f.Engine.ReadHistoryAsync()).Single().PreservedPath;
        f.Engine.Dispose();
        var journal = Path.Combine(f.Profile.StateDirectory, "history.jsonl");
        File.Delete(journal);
        foreach (var name in new[] { "history", "read", "diff" })
        {
            await new BackupCommand(name, f.Profile.Id, version, Mcp: true).RunAsync(catalog);
            False(File.Exists(journal));
        }
    }),
    ("Previously deleted files do not dilute mass changes", async () =>
    {
        using var f = new Fixture(root);
        for (var i = 0; i < 20; i++) f.Write(i.ToString(), "first");
        await f.Engine.InitializeAsync();
        var path = Path.Combine(f.Profile.StateDirectory, "state.json");
        var state = JsonFiles.Read<BackupState>(path);
        for (var i = 0; i < 150; i++) state.Files.Add($"old{i}", new FileRecord { DeletedFromSourceUtc = DateTimeOffset.UtcNow });
        JsonFiles.Write(path, state);
        f.Engine.Dispose();
        var catalog = new FolderCatalog(Path.Combine(f.Root, "a")) { MassChangeSensitivity = MassChangeSensitivity.High };
        catalog.Add(f.Profile);
        await using var session = new FolderSession(catalog, f.Profile);
        await session.Engine.ResumeAsync();
        for (var i = 0; i < 20; i++) f.Write(i.ToString(), "next");
        await Throws(() => session.Engine.SyncAsync());
        Equal(20, session.MassChange!.Tracked);
    }),
    ("Replacing a file while keeping its size and timestamp invalidates the cached hash", async () =>
    {
        using var f = new Fixture(root);
        f.Write("x", "old");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        await f.Engine.SyncAsync();
        f.Write("y", "new");
        File.SetLastWriteTimeUtc(f.Source("y"), File.GetLastWriteTimeUtc(f.Source("x")));
        File.Move(f.Source("y"), f.Source("x"), true);
        Equal(1, (await f.Engine.SyncAsync()).Copied);
        Equal("new", f.ReadBackup("x"));
    }),
    ("Journal failure reports a warning without losing the committed destination hash", async () =>
    {
        using var f = new Fixture(root);
        f.Write("x", "old");
        await f.Engine.InitializeAsync();
        await f.Engine.ResumeAsync();
        f.Write("x", "new");
        var messages = new List<string>();
        f.Engine.Message += messages.Add;
        using (File.Open(Path.Combine(f.Profile.StateDirectory, "history.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Equal(1, (await f.Engine.SyncAsync()).Copied);
        True(messages.Count >= 2);
        f.Reopen();
        var folder = Directory.GetDirectories(f.Profile.RecoveryDirectory, "backup-before-update-*").Single();
        File.Delete(Path.Combine(folder, "x"));
        var report = await f.Engine.VerifyIntegrityAsync();
        False(report.HistoryComplete);
        Equal(1, report.MissingCount);
        await f.Engine.ResumeAsync();
        Equal(0, (await f.Engine.SyncAsync()).Copied);
        True((await f.Engine.VerifyIntegrityAsync()).HistoryComplete);
        Equal(1, (await f.Engine.VerifyIntegrityAsync()).MissingCount);
    }),
    ("Offline file restore keeps resume intent and local restore finishes stopped", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        File.Delete(marker);
        var profile = catalog.Propose(source, backup, new());
        catalog.Add(profile);
        var file = Path.Combine(source, "file");
        File.WriteAllText(file, "original");
        await using var session = new FolderSession(catalog, profile);
        await session.InitializeAndStartAsync();
        await session.ShutdownAsync();
        Directory.Move(backup, backup + "-off");
        await Throws(() => session.BeginRestoreAsync());
        True(session.ShouldResume());
        var version = (await session.Engine.ReadHistoryAsync()).Single();
        File.WriteAllText(file, "edited");
        await session.ApplyPreparedAsync(async () => await session.Engine.PrepareHistoryRestoreAsync(version));
        await session.Engine.CompleteRestoreAsync();
        Equal("original", File.ReadAllText(file));
        Equal(BackupMode.Stopped, session.Engine.Status.Mode);
        False(session.ShouldResume());
    }),
    ("Local snapshot and history restore offline and Restored points to the previous source", async () =>
    {
        using var f = new Fixture(root);
        f.Write("x", "initial");
        await f.Engine.InitializeAsync();
        var entry = (await f.Engine.ReadHistoryAsync()).Single();
        f.Write("x", "snap");
        var snapshot = await f.Engine.CreateSnapshotAsync();
        Directory.Move(f.Profile.BackupDirectory, Path.Combine(f.Root, "off"));
        f.Reopen();
        await Throws(() => f.Engine.BeginRestoreAsync());
        Equal(BackupMode.Stopped, f.Engine.Status.Mode);
        await f.Engine.BeginRestoreAsync(local: true);
        await Throws(() => f.Engine.PrepareRestoreAsync(["x"]));
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareHistoryRestoreAsync(entry));
        Equal("initial", f.ReadSource("x"));
        var restored = (await f.Engine.ReadHistoryAsync()).First();
        Equal(HistoryKind.Restored, restored.Kind);
        True(restored.PreservesPreviousVersion && !entry.PreservesPreviousVersion);
        Equal(entry.Hash, restored.Hash);
        Equal(snapshot.Files.Single().Hash, restored.PreservedHash);
        Equal("snap", File.ReadAllText(f.Engine.GetPreservedPath(restored)!));
        await f.Engine.ApplyRestoreAsync(await f.Engine.PrepareSnapshotRestoreAsync(snapshot.Id));
        Equal("snap", f.ReadSource("x"));
        await f.Engine.CompleteRestoreAsync();
        f.Reopen();
        Equal(BackupMode.Stopped, f.Engine.Status.Mode);
        await Throws(() => f.Engine.ResumeAsync());
        False(Directory.Exists(f.Profile.BackupDirectory));
    }),
    ("Command returns the applied receipt with a warning when completion fails", async () =>
    {
        var area = Path.Combine(root, "rc");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Directory.CreateDirectory(Path.Combine(area, "s")).FullName, Path.Combine(area, "b"), new());
        catalog.Add(p);
        var path = Path.Combine(p.SourceDirectory, "x");
        File.WriteAllText(path, "one");
        await using var session = new FolderSession(catalog, p);
        await session.Engine.InitializeAsync();
        var entry = (await session.Engine.ReadHistoryAsync()).Single();
        File.WriteAllText(path, "two");
        File.WriteAllText(Path.Combine(p.BackupDirectory, "x"), "external");
        var result = await new BackupCommand("restore", p.Id, entry.PreservedPath, true).RunAsync(catalog, [session]);
        True(result.GetProperty("Completed").GetBoolean());
        True(result.GetProperty("Warning").GetString()!.Length > 0);
        Equal("one", File.ReadAllText(path));
        Equal("external", File.ReadAllText(Path.Combine(p.BackupDirectory, "x")));
        Equal(BackupMode.Restoring, session.Engine.Status.Mode);
    }),
    ("Command apply failure after writing leaves copying stopped in restore mode", async () =>
    {
        var area = Path.Combine(root, "rf");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Directory.CreateDirectory(Path.Combine(area, "s")).FullName, Path.Combine(area, "b"), new());
        catalog.Add(p);
        var path = Path.Combine(p.SourceDirectory, "x");
        File.WriteAllText(path, "one");
        await using var session = new FolderSession(catalog, p);
        await session.Engine.InitializeAsync();
        var entry = (await session.Engine.ReadHistoryAsync()).Single();
        File.WriteAllText(path, "two");
        await session.StartAsync();
        FileStream? journal = null;
        session.Engine.Message += _ =>
        {
            if (session.Engine.Status.Mode == BackupMode.Restoring)
                journal ??= File.Open(Path.Combine(p.StateDirectory, "history.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        };
        try { await Throws(() => new BackupCommand("restore", p.Id, entry.PreservedPath, true).RunAsync(catalog, [session])); }
        finally { journal?.Dispose(); }
        Equal("one", File.ReadAllText(path));
        Equal(BackupMode.Restoring, session.Engine.Status.Mode);
        False(session.IsRunning);
        False(session.ShouldResume());
    }),
    ("Long pipe commands deliver replies and locked sessions never report empty pending lists", async () =>
    {
        var area = Path.Combine(root, "lp");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Path.Combine(area, "s"), Path.Combine(area, "b"), new());
        catalog.Add(p);
        await using var session = new FolderSession(catalog, p);
        var command = new BackupCommand("pending", p.Id);
        await Throws(() => command.RunAsync(catalog));
        await Throws(() => new BackupCommand("status").RunAsync(catalog));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pipe = new CommandPipe(catalog.AppDirectory, async c =>
        {
            if (c.Name == "pending") return JsonSerializer.SerializeToElement("live");
            started.SetResult();
            await Task.Delay(10500);
            return JsonSerializer.SerializeToElement(new string('x', 65536));
        });
        var slow = CommandPipe.SendAsync(catalog.AppDirectory, new BackupCommand("status"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = CommandPipe.SendAsync(catalog.AppDirectory, command);
        Equal(65536, (await slow).GetString()!.Length);
        try { Equal("live", (await next).GetString()); }
        catch (SafetyException error) { Equal(L.T("処理中です。しばらくしてから再試行してください。"), error.Message); }
    }),
    ("Integrity reports a lost recovery folder but remembers retention purges", async () =>
    {
        var (catalog, source, backup, marker) = TakeoverFolders(root);
        File.Delete(marker);
        var profile = catalog.Propose(source, backup, new());
        catalog.Add(profile);
        File.WriteAllText(Path.Combine(source, "a"), "one");
        await using (var session = new FolderSession(catalog, profile))
        {
            var engine = session.Engine;
            await engine.InitializeAsync();
            var entry = (await engine.ReadHistoryAsync()).Single();
            Directory.Delete(Path.GetDirectoryName(engine.GetPreservedPath(entry)!)!, true);
            Equal(new IntegrityProblem("a", IntegrityProblemKind.Missing, entry),
                (await engine.VerifyIntegrityAsync()).Problems.Single());
            await engine.ResumeAsync();
            File.WriteAllText(Path.Combine(source, "a"), "second");
            await engine.SyncAsync();
            Equal(2, (await engine.VerifyIntegrityAsync()).HistoryCount);
            catalog.SetRetention(new(null, 0));
        }
        await using (var purge = new FolderSession(catalog, profile))
            Equal(0L, (await purge.Engine.PreviewRetentionAsync(catalog.Retention)).CurrentBytes);
        await using var reopened = new FolderSession(catalog, profile);
        var report = await reopened.Engine.VerifyIntegrityAsync();
        Equal(1, report.HistoryCount);
        Equal(1, report.MissingCount);
    }),
    ("Takeover filters both preview and restore", async () =>
    {
        var (catalog, source, backup, _) = TakeoverFolders(root);
        Directory.CreateDirectory(Path.Combine(backup, ".ssh"));
        File.WriteAllText(Path.Combine(backup, ".ssh", "a"), "x");
        File.WriteAllText(Path.Combine(backup, ".gitignore"), "*.log\n");
        foreach (var name in new[] { "a.tmp", "a.log", "a.bin", "a.txt" })
            File.WriteAllText(Path.Combine(backup, name), "x");
        File.WriteAllText(Path.Combine(backup, "big.txt"), "large");
        var filter = new FileFilter
        {
            ExcludedFolders = FileFilter.DefaultExcludedFolders, EnabledPresets = ["temporary"],
            Mode = FilterMode.Exclude, Extensions = [".bin"], MaxFileSizeBytes = 3, UseGitIgnore = true
        };
        var plan = await catalog.PreviewTakeoverAsync(source, backup, filter);
        Equal("a.txt", plan.ToRestore.Single());
        True(await catalog.ApplyTakeoverAsync(plan, true) != null);
        Equal(Path.Combine(source, "a.txt"), Directory.GetFileSystemEntries(source).Single());
        True(File.Exists(Path.Combine(backup, ".ssh", "a")));
    }),
    ("Takeover rejects hard links even after preview", async () =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var (catalog, source, backup, _) = TakeoverFolders(root);
        var path = Path.Combine(backup, "a");
        File.WriteAllText(path, "x");
        var plan = await catalog.PreviewTakeoverAsync(source, backup, new());
        True(Native.CreateHardLinkW(Path.Combine(source, "b"), path, IntPtr.Zero));
        await Throws(() => catalog.PreviewTakeoverAsync(source, backup, new()));
        await Throws(() => catalog.ApplyTakeoverAsync(plan, true));
        False(File.Exists(Path.Combine(source, "a")));
    }),
    ("Excluded directory links are skipped during initial copy", async () =>
    {
        using var f = new Fixture(root);
        var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "private"), "secret");
        if (OperatingSystem.IsWindows()) await CreateJunction(f.Source("node_modules"), outside);
        else Directory.CreateSymbolicLink(f.Source("node_modules"), outside);
        f.Write("keep", "ok");
        f.Configure(new FileFilter { EnabledPresets = ["node_modules"] });
        SourceSummary.Read(f.Profile.SourceDirectory, f.Profile.Filter);
        await f.Engine.InitializeAsync();
        False(Directory.Exists(f.Backup("node_modules")));
        Equal("ok", f.ReadBackup("keep"));
        ThrowsSync(() => FileInventory.Read(f.Profile.SourceDirectory));
    }),
    ("Gitignore distinguishes repeated separators and escaped bracket literals", () =>
    {
        using var f = new Fixture(root);
        f.Write(".gitignore", "//a\n/b\nc//d\ne//\n\\[x\\]\n\\#tag\n\\!keep\nx[ab\\]]\n");
        var rules = new GitIgnore();
        rules.Load(f.Profile.SourceDirectory, new FileInfo(f.Source(".gitignore")), default);
        foreach (var name in new[] { "a", "sub/a", "sub/b", "c/d", "x", "xc" }) False(rules.Ignores(name, false));
        False(rules.Ignores("e", true));
        foreach (var name in new[] { "b", "[x]", "sub/[x]", "#tag", "!keep", "x]", "xa" }) True(rules.Ignores(name, false));
        return Task.CompletedTask;
    }),
    ("Gitignore handles character classes, ranges and negation", () =>
    {
        using var f = new Fixture(root);
        f.Write(".gitignore", "[Ss]kip\n*-[0-9].txt\nx[!a]\n!keep-[3].txt\n");
        foreach (var name in new[] { "Skip", "a-5.txt", "xb", "a-b.txt", "xa", "keep-3.txt" })
            f.Write(name, "x");
        var scan = SourceSummary.Read(f.Profile.SourceDirectory, new() { UseGitIgnore = true });
        True(scan.Excluded.ToHashSet().SetEquals(["Skip", "a-5.txt", "xb"]));
        return Task.CompletedTask;
    }),
    ("Retention preview counts protected restore data without purging it", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "x");
        await f.Engine.InitializeAsync();
        var before = await f.Engine.PreviewRetentionAsync(new(null, 0));
        True(before.DeleteCount > 0 && before.CurrentBytes == before.DeleteBytes);
        await f.Engine.BeginRestoreAsync();
        Equal(before, await f.Engine.PreviewRetentionAsync(new(null, 0)));
    }),
    ("Snapshot listing isolates damage and blocks collection", async () =>
    {
        using var f = new Fixture(root);
        f.Write("a", "first");
        var good = await f.Engine.CreateSnapshotAsync();
        f.Write("a", "second");
        var bad = await f.Engine.CreateSnapshotAsync();
        var store = f.Engine.SnapshotDirectory;
        var filename = bad.Id + ".json";
        File.WriteAllText(Path.Combine(store, "manifests", filename), "{");
        Equal(good.Id, (await f.Engine.ListSnapshotsAsync()).Single().Id);
        var report = await f.Engine.ListSnapshotsWithDiagnosticsAsync();
        Equal(filename, report.DamagedManifests.Single());
        Equal(good.Id, report.Snapshots.Single().Id);
        await Throws(() => f.Engine.DeleteSnapshotAsync(good.Id));
        Equal(2, Directory.GetFiles(Path.Combine(store, "manifests")).Length);
        Equal(2, Directory.GetFiles(Path.Combine(store, "blobs")).Length);
    }),
    ("The in-use warning time applies to files that already wait", async () =>
    {
        var area = Path.Combine(root, "iw");
        var catalog = new FolderCatalog(Path.Combine(area, "a"));
        var p = catalog.Propose(Directory.CreateDirectory(Path.Combine(area, "s")).FullName, Path.Combine(area, "b"), new());
        catalog.Add(p);
        File.WriteAllText(Path.Combine(p.SourceDirectory, "x"), "one");
        using (var engine = new BackupEngine(p)) await engine.InitializeAsync();
        using var held = new FileStream(Path.Combine(p.SourceDirectory, "x"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using (var engine = new BackupEngine(p))
        {
            await engine.ResumeAsync();
            await engine.SyncAsync();
        }
        var path = Path.Combine(p.StateDirectory, "state.json");
        foreach (var (hours, warns) in new[] { (0.5, 1), (2.0, 2), (9.0, 3), (25.0, 4), (73.0, 5) })
        {
            // Waiting since then, as far as the saved state knows.
            var state = JsonFiles.Read<BackupState>(path);
            state.PendingFiles = [state.PendingFiles.Single() with { SinceUtc = DateTimeOffset.UtcNow.AddHours(-hours) }];
            JsonFiles.Write(path, state);
            await using var session = new FolderSession(catalog, p);
            await session.StartAsync();
            for (var i = 0; i < 200 && session.Health == FolderHealth.Copying; i++) await Task.Delay(50);
            foreach (var warning in Enum.GetValues<InUseWarning>())
            {
                catalog.InUseWarning = warning;
                Equal((int)warning < warns ? FolderHealth.NeedsAttention : FolderHealth.UpToDate, session.Health);
                Equal(1, session.PendingCount);
            }
            await session.ShutdownAsync();
        }
    }),
    ("The window fits the screen at every scale", () =>
    {
        Equal((100, 50, 900, 680), WindowPlacement.Fit(96, 100, 50, 0, 0, 1920, 1040));
        Equal((100, 50, 1800, 1360), WindowPlacement.Fit(192, 100, 50, 0, 0, 3840, 2080));
        Equal((0, 0, 1366, 720), WindowPlacement.Fit(192, 100, 50, 0, 0, 1366, 720));
        Equal((-1000, 40, 900, 680), WindowPlacement.Fit(96, -50, 0, -1920, 40, -100, 1040));
        foreach (var dpi in new uint[] { 96, 120, 144, 168, 192, 240, 288, 480 })
            foreach (var (left, top, right, bottom) in new[] { (0, 0, 1024, 728), (0, 48, 1366, 768), (-2560, -200, 0, 1240), (1920, 0, 5760, 2112) })
                foreach (var (startX, startY) in new[] { (0, 0), (-9000, -9000), (9000, 9000), (left, bottom) })
                {
                    var (x, y, width, height) = WindowPlacement.Fit(dpi, startX, startY, left, top, right, bottom);
                    True(x >= left && y >= top && x + width <= right && y + height <= bottom && width > 0 && height > 0);
                }
        return Task.CompletedTask;
    }),
    ("Long paths lose their middle and keep the folder name", () =>
    {
        Func<string, bool> Within(int length) => text => text.Length <= length;
        Equal(@"C:\a\b", PathText.ShortenMiddle(@"C:\a\b", Within(20)));
        Equal(@"OneDrive\…\Backup\Documents", PathText.ShortenMiddle(@"OneDrive\one\two\three\Backup\Documents", Within(28)));
        Equal(@"\\server\share\…\Documents", PathText.ShortenMiddle(@"\\server\share\one\two\Documents", Within(28)));
        Equal(@"…\Documents", PathText.ShortenMiddle(@"C:\one\two\Documents", Within(5)));
        Equal("/home/…/Documents", PathText.ShortenMiddle("/home/one/two/three/Documents", Within(20)));
        return Task.CompletedTask;
    })
};

foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures.Add(name); Console.WriteLine("FAIL " + name + Environment.NewLine + error); }
}
Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} tests passed. Isolated fixtures: {root}");
return failures.Count == 0 ? 0 : 1;

static string[] ScanFiles(Fixture f) => [.. Directory.GetFiles(f.Profile.StateDirectory, "state.json"),
    .. Directory.GetFiles(f.Profile.StateDirectory, "history.jsonl"), .. Directory.GetFiles(f.Profile.StateDirectory, "sync-*.jsonl")];

// Remember the management files as they are just before the named file is copied. The returned
// action puts them back and reopens the engine, as if the process had been killed there.
static Action<Action?> CaptureAt(Fixture f, string name)
{
    var saved = new Dictionary<string, byte[]>();
    f.Engine.Progress += progress =>
    {
        if (progress?.CurrentFile != name || saved.Count != 0) return;
        foreach (var path in ScanFiles(f))
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            saved.Add(path, copy.ToArray());
        }
    };
    return adjust =>
    {
        f.Engine.Dispose();
        foreach (var path in ScanFiles(f)) File.Delete(path);
        foreach (var (path, bytes) in saved) File.WriteAllBytes(path, bytes);
        True(ScanFiles(f).Length == 3);
        adjust?.Invoke();
        f.Reopen();
    };
}

// Killed after copying a, with the given content in b and before reaching c.
static async Task<Fixture> CrashedScan(string root, string written, bool appended = false, bool torn = false)
{
    var f = new Fixture(root);
    string[] names = ["a", "b", "c"];
    foreach (var name in names) f.Write(name, "old " + name);
    await f.Engine.InitializeAsync();
    await f.Engine.ResumeAsync();
    foreach (var name in names) f.Write(name, "new " + name);
    var crash = CaptureAt(f, "c");
    await f.Engine.SyncAsync();
    f.WriteBackup("b", written);
    f.WriteBackup("c", "old c");
    var history = Path.Combine(f.Profile.StateDirectory, "history.jsonl");
    var rows = File.ReadAllLines(history).SkipLast(1).ToArray();
    crash(() =>
    {
        if (appended) File.WriteAllLines(history, rows);
        var journal = Directory.GetFiles(f.Profile.StateDirectory, "sync-*.jsonl").Single();
        if (torn) File.WriteAllText(journal, File.ReadAllText(journal)[..^20]);
    });
    return f;
}

static (FolderCatalog, string, string, string) TakeoverFolders(string root)
{
    var area = Path.Combine(root, Guid.NewGuid().ToString("N")[..8]);
    var catalog = new FolderCatalog(Path.Combine(area, "app"));
    var source = Directory.CreateDirectory(Path.Combine(area, "s")).FullName;
    var backup = Directory.CreateDirectory(Path.Combine(area, "b")).FullName;
    var marker = Path.Combine(backup, PathSafety.MarkerName);
    JsonFiles.Write(marker, new BackupOwner(Guid.NewGuid().ToString("N"), "old-source", "old-backup"));
    File.AppendAllText(marker, "  ");
    return (catalog, source, backup, marker);
}

static async Task CreateJunction(string alias, string target)
{
    var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
    {
        FileName = "cmd.exe", Arguments = $"/c mklink /J \"{alias}\" \"{target}\"",
        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
    })!;
    await process.WaitForExitAsync();
    Equal(0, process.ExitCode);
}

static void True(bool condition) { if (!condition) throw new Exception("Expected true"); }
static void False(bool condition) => True(!condition);
static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}"); }
static async Task Throws(Func<Task> action)
{
    try { await action(); } catch (Exception error) when (error is IOException or ArgumentException or JsonException) { return; }
    throw new Exception("Expected a safe rejection");
}
static void ThrowsSync(Action action)
{
    try { action(); } catch (Exception error) when (error is IOException or ArgumentException or JsonException) { return; }
    throw new Exception("Expected a safe rejection");
}

sealed class InlineProgress(Action<CopyProgress> report) : IProgress<CopyProgress>
{
    public void Report(CopyProgress value) => report(value);
}

sealed class Fixture : IDisposable
{
    public string Root { get; }
    public BackupProfile Profile { get; private set; }
    public BackupEngine Engine { get; private set; }
    public Fixture(string parent)
    {
        Root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Profile = new BackupProfile
        {
            SourceDirectory = Path.Combine(Root, "source"), BackupDirectory = Path.Combine(Root, "backup"),
            StateDirectory = Path.Combine(Root, "state"), RecoveryDirectory = Path.Combine(Root, "recovery"),
            QuietSeconds = 1, ScanIntervalSeconds = 3
        };
        Directory.CreateDirectory(Profile.SourceDirectory);
        Engine = new BackupEngine(Profile);
    }
    public string Source(string relative) => Path.Combine(Profile.SourceDirectory, relative);
    public string Backup(string relative) => Path.Combine(Profile.BackupDirectory, relative);
    public void Write(string relative, string content) { Directory.CreateDirectory(Path.GetDirectoryName(Source(relative))!); File.WriteAllText(Source(relative), content); }
    public void WriteBackup(string relative, string content) { Directory.CreateDirectory(Path.GetDirectoryName(Backup(relative))!); File.WriteAllText(Backup(relative), content); }
    public string ReadSource(string relative) => File.ReadAllText(Source(relative));
    public string ReadBackup(string relative) => File.ReadAllText(Backup(relative));
    public void Reopen() { Engine.Dispose(); Engine = new BackupEngine(Profile); }
    public void Configure(FileFilter filter) { Engine.Dispose(); Profile = Profile with { Filter = filter }; Engine = new BackupEngine(Profile); }
    public void Dispose() => Engine.Dispose();
}

static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr security);
}

sealed class InterruptedStream : MemoryStream
{
    public override void CopyTo(Stream destination, int bufferSize)
    {
        destination.WriteByte(42);
        throw new IOException("Interrupted");
    }
}
