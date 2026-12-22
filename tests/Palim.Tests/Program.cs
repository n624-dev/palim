using System.Runtime.InteropServices;
using System.Text.Json;
using Palim.Core;

var root = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();
var tests = new (string Name, Func<Task> Run)[]
{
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
            await Throws(() => fixture.Engine.SyncAsync());
            Equal("before", fixture.ReadBackup("x.txt"));
        }
        Equal(1, (await fixture.Engine.SyncAsync()).Copied);
        Equal("after", fixture.ReadBackup("x.txt"));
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
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe", Arguments = $"/c mklink /J \"{alias}\" \"{fixture.Profile.SourceDirectory}\"",
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        })!;
        await process.WaitForExitAsync();
        Equal(0, process.ExitCode);
        ThrowsSync(() => PathSafety.Validate(fixture.Profile with { BackupDirectory = alias }));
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
    })
};

foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures.Add(name); Console.WriteLine("FAIL " + name + Environment.NewLine + error); }
}
Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} tests passed. Isolated fixtures: {root}");
return failures.Count == 0 ? 0 : 1;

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
