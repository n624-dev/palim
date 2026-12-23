using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Palim.Core;
using System.Text.Json;

namespace Palim.App;

/// <summary>One window showing one view at a time.</summary>
public sealed class MainWindow : Window
{
    private readonly ContentControl host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
    private readonly ProgressBar working = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid root;
    private Action? refresh;
    private bool refreshQueued;
    private bool busy;
    private bool closing;
    private bool trayHintShown;
    private readonly Tray tray;
    private readonly CancellationTokenSource startup = new();
    private CommandPipe? commands;
    private readonly HashSet<string> announced = [];
    public AppModel Model { get; private set; } = null!;

    public MainWindow()
    {
        var title = new TextBlock { Text = "Palim", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        var bar = new Grid { Height = 32, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { title } };
        root = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() }, Children = { bar, host, working } };
        Grid.SetRow(host, 1);
        Grid.SetRow(working, 1);
        Title = title.Text;
        Content = root;
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(bar);
        // Windows can change its colors while the app runs; its own window buttons do not follow by themselves.
        void MatchButtons() => AppWindow.TitleBar.PreferredTheme = root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        root.ActualThemeChanged += (_, _) => MatchButtons();
        root.Loaded += (_, _) => MatchButtons();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        SizeToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this));

        AppWindow.Closing += OnClosing;

        tray = new Tray(WinRT.Interop.WindowNative.GetWindowHandle(this), AppContext.BaseDirectory);
        tray.Open += BringForward;
        tray.Menu = TrayMenu;
        // Never hold up shutdown; give an in-flight copy a moment to finish.
        tray.SessionEnding += () =>
        {
            if (commands != null) Task.Run(Model.ShutdownAsync).Wait(TimeSpan.FromSeconds(4));
        };
    }

    private Task<JsonElement> HandleCommandAsync(BackupCommand command)
    {
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (busy || commands == null) { done.SetException(new SafetyException(L.T("処理中です。"))); return; }
            var sessions = Model.Sessions.ToArray();
            await RunAsync(async () =>
            {
                try { done.SetResult(await Task.Run(() => command.RunAsync(Model.Catalog, sessions))); }
                catch (Exception error) { done.SetException(error); }
            });
            UpdateTray();
        })) done.SetException(new SafetyException(L.T("処理中です。")));
        return done.Task;
    }

    private IReadOnlyList<(string, Action)> TrayMenu()
    {
        var entries = new List<(string, Action)> { (L.T("開く"), BringForward) };
        if (commands != null && !busy && Model.Sessions.Any(s => s.IsRunning))
            entries.Add((L.T("すべて一時停止"), () => Run(async () => { foreach (var s in Model.Sessions.Where(s => s.IsRunning).ToArray()) await s.PauseAsync(); })));
        else if (commands != null && !busy && Model.Sessions.Any(HomeViews.CanResume))
            entries.Add((L.T("すべて再開"), () => Run(async () => { foreach (var s in Model.Sessions.Where(HomeViews.CanResume).ToArray()) await s.StartAsync(); })));
        entries.Add((L.T("終了"), RequestExit));
        return entries;
    }

    private const string HeldKey = ":mass";

    private void UpdateTray()
    {
        var health = Model.Sessions.Select(s => s.Health).ToArray();
        var (icon, text) = health.Length == 0 ? ("app.ico", L.T("未設定"))
            : health.Any(h => h is FolderHealth.NeedsAttention or FolderHealth.NotReady) ? ("tray-warn.ico", L.T("確認が必要です"))
            : health.Contains(FolderHealth.Copying) ? ("tray-copy.ico", L.T("コピー中"))
            : health.All(h => h == FolderHealth.UpToDate) ? ("tray-ok.ico", L.T("すべて最新です"))
            : ("tray-pause.ico", L.T("一時停止中"));
        tray.SetState(icon, "Palim: " + text);
        foreach (var session in Model.Sessions)
        {
            if (session.MassChange == null) announced.Remove(session.Profile.Id + HeldKey);
            else if (announced.Add(session.Profile.Id + HeldKey))
                tray.Notify(L.F($"{session.Name}: 大量の変更を検出し、コピーを止めました。"));
            if (session.Status?.Mode != BackupMode.NeedsReview) announced.Remove(session.Profile.Id);
            else if (announced.Add(session.Profile.Id))
                tray.Notify(L.F($"{session.Name}: コピー先の変更を検出し、上書きを止めました。"));
        }
    }

    public async Task StartAsync(bool background)
    {
        working.Visibility = Visibility.Visible;
        if (!background) Activate();
        try
        {
            // A standalone command releases its folder locks before releasing commands.lock.
            commands = await CommandPipe.StartAsync(Program.DataDirectory, HandleCommandAsync, startup.Token);
            Model = new AppModel(Program.DataDirectory, action => DispatcherQueue.TryEnqueue(() => action()));
            Model.Changed += QueueRefresh;
            Model.Changed += UpdateTray;
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            var listener = commands;
            commands = null;
            if (listener != null) await listener.DisposeAsync();
            Show(new TextBlock { Text = error.Message, TextWrapping = TextWrapping.Wrap });
            tray.Notify(error.Message);
            return;
        }
        finally { working.Visibility = Visibility.Collapsed; }
        ShowHome();
        UpdateTray();
        await Model.ResumeAsync();
        UpdateTray();
        if (Model.Sessions.Any(s => !s.IsRunning && s.ShouldResume()))
            tray.Notify(L.T("バックアップを再開できませんでした。画面を開いて確認してください。"));
    }

    // Progress arrives once per file, so refreshes are merged.
    private void QueueRefresh()
    {
        if (refreshQueued) return;
        refreshQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { refreshQueued = false; refresh?.Invoke(); });
    }

    /// <summary>Replaces the current view; update is called whenever a folder's state changes.</summary>
    public void Show(UIElement view, Action? update = null)
    {
        refresh = update;
        host.Content = view;
        update?.Invoke();
    }

    public void ShowHome() => Show(HomeViews.Build(this, out var update), update);

    public async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        host.IsEnabled = false;
        working.Visibility = Visibility.Visible;
        try { await action(); }
        catch (Exception error)
        {
            Model.Write(L.T("処理を中止しました: ") + error.Message);
            // File errors are explained; the original text stays in the log above.
            var shown = error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                ? CopyError.Describe(error) : error.Message;
            await AlertAsync(L.T("処理を中止しました"), shown);
        }
        finally
        {
            busy = false;
            host.IsEnabled = true;
            working.Visibility = Visibility.Collapsed;
            refresh?.Invoke();
        }
    }

    public void Run(Func<Task> action) => _ = RunAsync(action);

    public async Task<bool> AskAsync(string title, object content, string yes, string? no = null) =>
        await new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, Content = content,
            PrimaryButtonText = yes, CloseButtonText = no ?? L.T("やめる"), DefaultButton = ContentDialogButton.Primary
        }.ShowAsync() == ContentDialogResult.Primary;

    public async Task AlertAsync(string title, string message) =>
        await new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, Content = message, CloseButtonText = L.T("閉じる") }.ShowAsync();

    /// <summary>Every name, in a list that scrolls and only builds the rows on screen.</summary>
    public async Task ShowListAsync(string title, IReadOnlyList<string> items) =>
        await new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = L.F($"{title}（{items.Count}件）"), CloseButtonText = L.T("閉じる"),
            Content = new ListView
            {
                ItemsSource = items, SelectionMode = ListViewSelectionMode.None,
                Width = 480, Height = Math.Max(160, root.ActualHeight - 260)
            }
        }.ShowAsync();

    public async Task<string?> PickFolderAsync() =>
        (await new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path;

    public void BringForward() => DispatcherQueue.TryEnqueue(() =>
    {
        (AppWindow.Presenter as OverlappedPresenter)?.Restore();
        AppWindow.Show();
        Activate();
    });

    public void RequestExit() => DispatcherQueue.TryEnqueue(async () => await ExitAsync());

    private async Task ExitAsync()
    {
        if (closing) return;
        if (busy)
        {
            BringForward();
            Model.Write(L.T("現在の処理が完了してから終了してください。"));
            return;
        }
        busy = true;
        host.IsEnabled = false;
        startup.Cancel();
        if (commands != null)
        {
            try { await commands.DisposeAsync(); }
            catch (Exception error) { Model.Write(error.Message); }
            try { await Model.ShutdownAsync(); }
            catch (Exception error) { Model.Write(error.Message); }
        }
        closing = true;
        tray.Dispose();
        Close();
    }

    // Closing the window keeps the backup running in the notification area.
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        sender.Hide();
        if (trayHintShown) return;
        trayHintShown = true;
        tray.Notify(L.T("タスクトレイに常駐しています。終了はアイコンの右クリックから行います。"));
    }

    /// <summary>900×680 at the screen's scale, but never larger than or outside the area above the taskbar.</summary>
    private void SizeToScreen(IntPtr window)
    {
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2 /* nearest */), ref monitor))
        {
            var (wide, tall) = WindowPlacement.Size(GetDpiForWindow(window));
            AppWindow.Resize(new Windows.Graphics.SizeInt32(wide, tall));
            return;
        }
        var work = monitor.Work;
        var (x, y, width, height) = WindowPlacement.Fit(GetDpiForWindow(window), AppWindow.Position.X, AppWindow.Position.Y,
            work.Left, work.Top, work.Right, work.Bottom);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
