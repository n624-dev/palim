using System.Diagnostics;
using Palim.Core;

namespace Palim.App;

public sealed record UiSettings { public string Layout { get; init; } = "A"; }

/// <summary>The folders and settings shared by every view.</summary>
public sealed class AppModel
{
    private readonly string uiPath;
    public FolderCatalog Catalog { get; }
    public List<FolderSession> Sessions { get; } = [];
    public UiSettings Ui { get; private set; } = new();
    public List<string> Log { get; } = [];
    public event Action? Changed;
    private readonly Action<Action> post;

    public AppModel(string appDirectory, Action<Action> post)
    {
        this.post = post;
        uiPath = Path.Combine(appDirectory, "ui.json");
        Catalog = new FolderCatalog(appDirectory);
        try { if (File.Exists(uiPath)) Ui = JsonFiles.Read<UiSettings>(uiPath); }
        catch (Exception error) { Write(L.T("画面の設定を読めません: ") + error.Message); }
        foreach (var profile in Catalog.Folders) Attach(profile);
    }

    public FolderSession Attach(BackupProfile profile)
    {
        var session = new FolderSession(Catalog, profile);
        session.Changed += () => post(() => Changed?.Invoke());
        session.Message += message => post(() => Write(message));
        Sessions.Add(session);
        if (session.LoadError is { } error) Write($"{session.Name}: {error}");
        return session;
    }

    public void Write(string message)
    {
        Log.Add($"{DateTimeOffset.Now:HH:mm:ss} {message}");
        if (Log.Count > 300) Log.RemoveRange(0, 100);
    }

    public void SetLayout(string layout)
    {
        Ui = Ui with { Layout = layout };
        Directory.CreateDirectory(Catalog.AppDirectory);
        JsonFiles.Write(uiPath, Ui);
    }

    public async Task<FolderSession> AddAsync(string source, string destination, FileFilter filter)
    {
        var profile = Catalog.Propose(source, destination, filter);
        Catalog.Add(profile);
        var session = Attach(profile);
        try { await session.InitializeAndStartAsync(); }
        catch
        {
            // Nothing was claimed in the destination, so the entry can be dropped and corrected.
            if (session.Status?.Initialized != true && !File.Exists(Path.Combine(profile.BackupDirectory, PathSafety.MarkerName)))
                await RemoveAsync(session, forget: true);
            throw;
        }
        return session;
    }

    public async Task RemoveAsync(FolderSession session, bool forget = false)
    {
        Catalog.EnsureCanRemove(session.Profile.Id);
        if (session.IsRunning) await session.PauseAsync();
        await session.DisposeAsync();
        Sessions.Remove(session);
        Catalog.Remove(session.Profile.Id, forget);
    }

    // OneDrive or a drive may not be ready right after logon, so a failed resume is retried a few times.
    public async Task ResumeAsync()
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var failed = false;
            foreach (var session in Sessions.ToArray())
            {
                try { if (!session.IsRunning && session.ShouldResume()) await session.StartAsync(); }
                catch (Exception error) { failed = true; Write(L.F($"{session.Name}: 再開できません（{attempt}/5）: {CopyError.Describe(error)}")); Write(error.Message); }
            }
            Changed?.Invoke();
            if (!failed) return;
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    public async Task ShutdownAsync()
    {
        foreach (var session in Sessions) await session.DisposeAsync();
    }

    public static void OpenDirectory(string path)
    {
        PathSafety.EnsureNoLinks(path);
        if (!Directory.Exists(path)) throw new SafetyException(L.T("このフォルダーはまだ作成されていません。"));
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }
}
