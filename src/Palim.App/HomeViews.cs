using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>The home screen in its three selectable layouts. All offer the same actions.</summary>
internal static class HomeViews
{
    public static UIElement Build(MainWindow window, out Action update)
    {
        var view = Layout(window, out update);
        if (window.Model.Catalog.PendingTakeovers is not [var stopped, ..]) return view;
        // A takeover that stopped partway holds its source until the files have been looked at.
        var notice = Ui.Card(Ui.Columns(16, (Ui.Text(L.T("途中で止まった引き継ぎがあります")), 0),
            (Ui.Button(L.T("内容を確認"), () => window.Run(async () =>
            {
                if (!await window.AskAsync(L.T("途中で止まった引き継ぎがあります"),
                        L.F($"作業元に、戻しかけのファイルがあるかもしれません。確認するまで、このフォルダーの自動コピーは始まりません。\n\n作業元: {stopped.SourceDirectory}\nコピー先: {stopped.BackupDirectory}"),
                        L.T("確認した"))) return;
                window.Model.Catalog.ConfirmPartialTakeover(stopped);
                window.ShowHome();
            }), accent: true), -1)));
        notice.Margin = new Thickness(32, 12, 32, 0);
        var grid = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() }, Children = { notice, (FrameworkElement)view } };
        Grid.SetRow((FrameworkElement)view, 1);
        return grid;
    }

    private static UIElement Layout(MainWindow window, out Action update)
    {
        if (window.Model.Sessions.Count == 0) { update = () => { }; return Welcome(window); }
        return window.Model.Ui.Layout switch { "B" => List(window, out update), "C" => Navigation(window, out update), _ => Glance(window, out update) };
    }

    private static UIElement Welcome(MainWindow window) => Ui.Scroll(Ui.Stack(14,
        Ui.Icon("\uE753", 72),
        Ui.Text(L.T("バックアップするフォルダーを追加しましょう"), "Title", center: true),
        Centered(Ui.Button(L.T("＋ フォルダーを追加"), () => FolderView.Add(window), accent: true)),
        Footer(window)), 520);

    private static FrameworkElement Centered(FrameworkElement element) { element.HorizontalAlignment = HorizontalAlignment.Center; return element; }

    private static FrameworkElement Footer(MainWindow window) => Centered(Ui.Row(8,
        Ui.Link(L.T("記録"), () => SettingsView.Records(window)), Ui.Link(L.T("設定"), () => SettingsView.Settings(window))));

    // ---- shared pieces ----

    /// <summary>The overall state: the most urgent folder wins.</summary>
    private static (FrameworkElement Mark, TextBlock Title, TextBlock Detail, Button Toggle, Action Update) Summary(MainWindow window, double size)
    {
        var mark = new StatusMark(size);
        var title = Ui.Text("", size > 60 ? "TitleLargeTextBlockStyle" : "SubtitleTextBlockStyle");
        var detail = Ui.Text("", "Sub");
        var toggle = new Button();
        toggle.Click += (_, _) => window.Run(async () =>
        {
            var running = window.Model.Sessions.Where(s => s.IsRunning).ToArray();
            if (running.Length > 0) foreach (var session in running) await session.PauseAsync();
            else foreach (var session in window.Model.Sessions.Where(CanResume)) await session.StartAsync();
        });
        void Update()
        {
            var all = window.Model.Sessions;
            var attention = all.Where(s => s.Health is FolderHealth.NeedsAttention or FolderHealth.NotReady).ToArray();
            var copying = all.FirstOrDefault(s => s.Health == FolderHealth.Copying);
            var paused = all.Count(s => s.Health == FolderHealth.Paused);
            var (health, head, text) =
                attention.Length > 0 ? (FolderHealth.NeedsAttention, L.T("確認が必要です"), $"{attention[0].Name}: {Ui.Describe(attention[0])}") :
                copying != null ? (FolderHealth.Copying, copying.Progress is { Total: > 0 } ? L.T("コピー中…") : L.T("確認中…"),
                    copying.Progress?.CurrentFile is { } file ? L.F($"{copying.Name} の {file} をコピーしています") : L.F($"{copying.Name} の内容を確認しています")) :
                all.Any(s => s.Health == FolderHealth.Restoring) ? (FolderHealth.Restoring, L.T("復元の途中です"), "") :
                paused == all.Count ? (FolderHealth.Paused, L.T("一時停止中"), "") :
                paused > 0 ? (FolderHealth.Paused, L.T("一部が一時停止中"), L.F($"{all.Count}フォルダー中 {paused}つを止めています。")) :
                (FolderHealth.UpToDate, L.T("すべて最新です"), all.Sum(s => s.PendingCount) is var waiting and > 0
                    ? L.F($"使用中の{waiting}件は閉じたあとコピーします") : L.F($"{all.Count}フォルダー"));
            mark.Show(health);
            title.Text = head;
            detail.Text = text;
            detail.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = all.Any(s => s.IsRunning) ? L.T("すべて一時停止") : L.T("すべて再開");
        }
        return (mark, title, detail, toggle, Update);
    }

    /// <summary>The one action a folder's state calls for, next to the menu with everything else.</summary>
    private static (Button Main, Action Update) MainAction(MainWindow window, FolderSession session)
    {
        var button = new Button { MinWidth = 120 };
        button.Click += (_, _) =>
        {
            if (session.Health == FolderHealth.NotReady) window.Run(session.InitializeAndStartAsync);
            else if (session.Status?.Mode == BackupMode.NeedsReview) window.Run(() => KeepComputerVersionAsync(window, session));
            else if (HeldForReview(session)) window.Run(() => ReviewMassChangeAsync(window, session));
            else if (NeedsPendingLook(session)) window.Run(() => ShowPendingAsync(window, session));
            else RestoreView.Open(window, session);
        };
        void Update()
        {
            button.Content = session.Health == FolderHealth.NotReady ? L.T("もう一度コピー")
                : session.Status?.Mode == BackupMode.NeedsReview ? L.T("確認して続ける")
                : HeldForReview(session) ? L.T("変更を確認")
                : session.Status?.Mode == BackupMode.Restoring ? L.T("復元を続ける")
                : NeedsPendingLook(session) ? L.T("保留を見る") : L.T("ファイルを戻す");
            button.IsEnabled = session.Status != null;
        }
        return (button, Update);
    }

    // A folder held for a mass change waits for its own confirmation.
    internal static bool CanResume(FolderSession session) =>
        session.Status is { Initialized: true, Mode: BackupMode.Stopped, MassChange: null };

    private static bool HeldForReview(FolderSession session) =>
        session.MassChange != null && session.Status?.Mode == BackupMode.Stopped;

    private static async Task ReviewMassChangeAsync(MainWindow window, FolderSession session)
    {
        if (session.MassChange is not { } held) return;
        var list = new ListView { ItemsSource = held.Paths, SelectionMode = ListViewSelectionMode.None, Height = 240 };
        var summary = Ui.Text(L.F($"上書き {held.Overwrites} 件、削除 {held.Deletions} 件。続けると、上書き前の内容を退避してコピー先を更新します。"));
        if (!await window.AskAsync(L.F($"{session.Name}: 大量の変更があります"), Ui.Stack(10, summary, list), L.T("このままコピーする"))) return;
        await session.ApproveMassChange();
        await session.StartAsync();
    }

    private static async Task VerifyAsync(MainWindow window, FolderSession session)
    {
        var report = await session.VerifyIntegrityAsync();
        if (report.Problems.Count == 0 && report.HistoryComplete)
        {
            await window.AlertAsync(L.T("問題はありません"), L.F($"{report.VerifiedCount} 件を確認しました。"));
            return;
        }
        var lines = report.Problems.Select(p => $"{p.RelativePath} — " + (p.Kind switch
        {
            IntegrityProblemKind.Missing => L.T("見つからない"),
            IntegrityProblemKind.Changed => L.T("内容が違う"),
            _ => L.T("読めない")
        }) + (p.History == null ? "" : L.T("（退避データ）"))).ToList();
        if (!report.HistoryComplete) lines.Add(L.T("履歴の一部が読めません"));
        await window.ShowListAsync(L.T("問題が見つかりました"), lines);
    }

    // Files still waiting quietly leave the main button alone; the menu lists them.
    private static bool NeedsPendingLook(FolderSession session) => session.PendingCount > 0
        && session.Health == FolderHealth.NeedsAttention && session.Status?.Mode is BackupMode.Running or BackupMode.Stopped;

    private static Task ShowPendingAsync(MainWindow window, FolderSession session) =>
        window.ShowListAsync(session.LastSuccessfulScanUtc is { } at
                ? L.F($"保留中（最後の完了 {at.ToLocalTime():M/d H:mm}）") : L.T("保留中"),
            session.PendingFiles.Select(f => $"{f.RelativePath} — {f.Reason}").ToArray());

    private static async Task KeepComputerVersionAsync(MainWindow window, FolderSession session)
    {
        if (!await window.AskAsync(L.T("パソコンの内容で続けますか？"),
            L.T("コピー先がこのアプリ以外で変更されています。\n\nコピー先の今の内容を退避してから、パソコンの内容で上書きして再開します。\n\nコピー先の内容をパソコンに戻したい場合は「やめる」を押し、… から「ファイルを戻す」を使ってください。"), L.T("退避して続ける"))) return;
        if (session.IsRunning) await session.PauseAsync();
        var folder = await Task.Run(() => session.Engine.PreserveDestinationAndReconcileAsync());
        window.Model.Write(L.T("コピー先の変更の退避先: ") + folder);
        await session.StartAsync();
    }

    private static Button Menu(MainWindow window, FolderSession session)
    {
        var flyout = new MenuFlyout();
        flyout.Opening += (_, _) =>
        {
            flyout.Items.Clear();
            foreach (var (text, action, enabled) in Actions(window, session))
            {
                var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
                item.Click += (_, _) => action();
                flyout.Items.Add(item);
            }
        };
        var menu = new Button { Content = Ui.Icon("\uE712", 16), Flyout = flyout };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(menu, "HomeViewsMenu");
        return menu;
    }

    private static IEnumerable<(string, Action, bool)> Actions(MainWindow window, FolderSession session)
    {
        var status = session.Status;
        yield return (L.T("ファイルを戻す"), () => RestoreView.Open(window, session), status?.Initialized == true);
        yield return (L.T("履歴"), () => HistoryView.Open(window, session), status?.Initialized == true);
        yield return (L.T("スナップショット"), () => SnapshotView.Open(window, session), status?.Initialized == true);
        yield return (L.T("整合性を確認"), () => window.Run(() => VerifyAsync(window, session)), status?.Initialized == true);
        if (session.PendingCount > 0) yield return (L.T("保留を見る"), () => window.Run(() => ShowPendingAsync(window, session)), true);
        yield return (L.T("コピー先を追加"), () => FolderView.AddDestination(window, session), status?.Initialized == true);
        yield return (L.T("コピー先を開く"), () => window.Run(() => { AppModel.OpenDirectory(session.Profile.BackupDirectory); return Task.CompletedTask; }), true);
        yield return (L.T("コピーするファイルを変更"), () => FolderView.Edit(window, session), status?.Mode is BackupMode.Running or BackupMode.Stopped);
        yield return (session.IsRunning ? L.T("一時停止") : L.T("再開"), () => window.Run(() => session.IsRunning ? session.PauseAsync() : session.StartAsync()),
            status is { Initialized: true, Mode: BackupMode.Running or BackupMode.Stopped, MassChange: null });
        yield return (L.T("一覧から外す"), () => window.Run(async () =>
        {
            if (!await window.AskAsync(L.F($"{session.Name} を一覧から外しますか？"), L.T("自動コピーをやめます。コピー先のファイル、設定、退避データは削除しません。"), L.T("外す"))) return;
            await window.Model.RemoveAsync(session);
            window.ShowHome();
        }), status?.Mode != BackupMode.Restoring);
    }

    private static (UIElement Card, Action Update) FolderCard(MainWindow window, FolderSession session)
    {
        var mark = new StatusMark(22);
        var detail = Ui.Text("", "Sub");
        var (main, updateMain) = MainAction(window, session);
        // Cut in the middle: two destinations often differ only at the end.
        var target = Ui.Columns(4, (Ui.Text("→", "Sub"), -1), (Ui.PathText(session.Profile.BackupDirectory, "Sub",
            $"{session.Profile.SourceDirectory}\n→ {session.Profile.BackupDirectory}"), 0));
        var card = Ui.Card(Ui.Columns(14, (mark, -1),
            (Ui.Stack(2, Ui.Text(session.FolderName, "BodyStrongTextBlockStyle"), detail, target), 0),
            (Ui.Row(8, main, Menu(window, session)), -1)));
        return (card, () => { mark.Show(session.Health); detail.Text = Ui.Describe(session); updateMain(); });
    }

    // ---- A: one glance ----

    private static UIElement Glance(MainWindow window, out Action update)
    {
        var (mark, title, detail, toggle, updateSummary) = Summary(window, 96);
        title.HorizontalAlignment = detail.HorizontalAlignment = HorizontalAlignment.Center;
        detail.TextAlignment = TextAlignment.Center;
        var cards = window.Model.Sessions.Select(s => FolderCard(window, s)).ToArray();
        var add = Ui.Button(L.T("＋ フォルダーを追加"), () => FolderView.Add(window));
        add.HorizontalAlignment = HorizontalAlignment.Stretch;
        var panel = Ui.Stack(12, Centered(mark), title, detail, Centered(toggle));
        foreach (var (card, _) in cards) panel.Children.Add(card);
        panel.Children.Add(add);
        panel.Children.Add(Footer(window));
        update = () => { updateSummary(); foreach (var (_, one) in cards) one(); };
        return Ui.Scroll(panel);
    }

    // ---- B: list ----

    private static UIElement List(MainWindow window, out Action update)
    {
        var (mark, title, detail, toggle, updateSummary) = Summary(window, 40);
        var banner = Ui.Card(Ui.Columns(16, (mark, -1), (Ui.Stack(2, title, detail), 0), (toggle, -1)));
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var rows = new List<Action>();
        foreach (var session in window.Model.Sessions)
        {
            var status = new StatusMark(20);
            var state = Ui.Text("", "Sub");
            var (main, updateMain) = MainAction(window, session);
            var target = Ui.PathText(session.Profile.BackupDirectory);
            var row = Ui.Columns(12, (status, -1), (Ui.Text(session.FolderName, "BodyStrongTextBlockStyle"), 110),
                (Ui.Stack(2, target, state), 0), (Ui.Row(8, main, Menu(window, session)), -1));
            list.Items.Add(new ListViewItem { Content = row, Tag = session, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8, 12, 8) });
            rows.Add(() => { status.Show(session.Health); state.Text = Ui.Describe(session); updateMain(); });
        }
        list.SelectedIndex = 0;
        var commands = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, HorizontalAlignment = HorizontalAlignment.Left };
        void Command(Symbol symbol, string label, Action<FolderSession> action)
        {
            var button = new AppBarButton { Icon = new SymbolIcon(symbol), Label = label };
            button.Click += (_, _) => { if ((list.SelectedItem as ListViewItem)?.Tag is FolderSession chosen) action(chosen); };
            commands.PrimaryCommands.Add(button);
        }
        Command(Symbol.Add, L.T("フォルダーを追加"), _ => FolderView.Add(window));
        Command(Symbol.Undo, L.T("ファイルを戻す"), s => RestoreView.Open(window, s));
        Command(Symbol.Clock, L.T("履歴"), s => { if (s.Status?.Initialized == true) HistoryView.Open(window, s); });
        Command(Symbol.OpenLocal, L.T("コピー先を開く"), s => window.Run(() => { AppModel.OpenDirectory(s.Profile.BackupDirectory); return Task.CompletedTask; }));
        Command(Symbol.Setting, L.T("条件を変更"), s => FolderView.Edit(window, s));
        // The rest of a folder's actions live in the overflow menu, as in the other layouts.
        var verify = new AppBarButton { Label = L.T("整合性を確認") };
        verify.Click += (_, _) => { if ((list.SelectedItem as ListViewItem)?.Tag is FolderSession { Status.Initialized: true } chosen) window.Run(() => VerifyAsync(window, chosen)); };
        commands.SecondaryCommands.Add(verify);
        var another = new AppBarButton { Label = L.T("コピー先を追加") };
        another.Click += (_, _) => { if ((list.SelectedItem as ListViewItem)?.Tag is FolderSession { Status.Initialized: true } chosen) FolderView.AddDestination(window, chosen); };
        commands.SecondaryCommands.Add(another);
        var snapshots = new AppBarButton { Label = L.T("スナップショット") };
        snapshots.Click += (_, _) => { if ((list.SelectedItem as ListViewItem)?.Tag is FolderSession { Status.Initialized: true } chosen) SnapshotView.Open(window, chosen); };
        commands.SecondaryCommands.Add(snapshots);
        var panel = Ui.Stack(12, banner, commands, Ui.Card(list), Footer(window));
        update = () => { updateSummary(); foreach (var row in rows) row(); };
        return Ui.Scroll(panel, 860);
    }

    // ---- C: settings app ----

    private static UIElement Navigation(MainWindow window, out Action update)
    {
        var (mark, title, detail, toggle, updateSummary) = Summary(window, 48);
        var panel = Ui.Stack(10, Ui.Text(L.T("状態"), "Title"), Ui.Card(Ui.Columns(16, (mark, -1), (Ui.Stack(2, title, detail), 0), (toggle, -1))));
        var rows = new List<Action>();
        foreach (var session in window.Model.Sessions)
        {
            var status = new StatusMark(18);
            var state = Ui.Text("", "Sub");
            var (main, updateMain) = MainAction(window, session);
            // Folders that share a name are told apart by their destination, also while closed.
            var name = Ui.Text(session.FolderName, "BodyStrongTextBlockStyle");
            var header = session.Name == session.FolderName
                ? Ui.Columns(12, (status, -1), (name, -1), (state, 0))
                : Ui.Columns(12, (status, -1), (Ui.Stack(2, name, Ui.PathText(session.Profile.BackupDirectory)), 0), (state, -1));
            var body = Ui.Stack(8, Ui.Text($"{session.Profile.SourceDirectory} → {Ui.ShortPath(session.Profile.BackupDirectory)}", "Sub"), Ui.Row(8, main, Menu(window, session)));
            body.Margin = new Thickness(0, 8, 0, 0); // Keeps the opened text clear of the header.
            panel.Children.Add(new Expander
            {
                Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = window.Model.Sessions.Count == 1,
                Content = body
            });
            rows.Add(() => { status.Show(session.Health); state.Text = Ui.Describe(session); updateMain(); });
        }
        panel.Children.Add(Ui.Button(L.T("＋ フォルダーを追加"), () => FolderView.Add(window), accent: true));
        var navigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left, OpenPaneLength = 200, IsSettingsVisible = true,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsPaneToggleButtonVisible = false,
            Content = Ui.Scroll(panel)
        };
        var home = new NavigationViewItem { Content = L.T("状態"), Icon = new SymbolIcon(Symbol.Home), Tag = "home" };
        navigation.MenuItems.Add(home);
        navigation.MenuItems.Add(new NavigationViewItem { Content = L.T("記録"), Icon = new SymbolIcon(Symbol.List), Tag = "records" });
        navigation.SelectedItem = home;
        // The built-in settings entry is labelled in the Windows language, which can differ from the app's.
        navigation.Loaded += (_, _) => { if (navigation.SettingsItem is not NavigationViewItem settings) return;
            settings.Content = L.T("設定");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settings, L.T("設定")); // What a screen reader says.
        };
        navigation.SelectionChanged += (_, args) =>
        {
            if (args.IsSettingsSelected) SettingsView.Settings(window);
            else if ((args.SelectedItem as NavigationViewItem)?.Tag as string == "records") SettingsView.Records(window);
        };
        update = () => { updateSummary(); foreach (var row in rows) row(); };
        return navigation;
    }
}
