using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>Pick files, check what will change, done.</summary>
internal static class RestoreView
{
    public static void Open(MainWindow window, FolderSession session) => window.Run(() => ShowAsync(window, session));

    private static async Task ShowAsync(MainWindow window, FolderSession session)
    {
        if (session.Engine.Status.Mode == BackupMode.Restoring && !Directory.Exists(session.Profile.BackupDirectory))
        {
            if (await window.AskAsync(L.T("コピー先に接続できません"), L.T("自動コピーを停止したまま復元を終えますか？"), L.T("復元を終える")))
                await FinishAsync(window, session);
            return;
        }
        var changes = await Task.Run(() => session.Engine.PreviewAsync());
        await session.BeginRestoreAsync();
        var boxes = changes.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).Select(c =>
        {
            var state = Ui.Text(c.CanSelectForRestore ? Label(c.Action) : L.T("保留中"), "Sub");
            var path = Ui.Text(c.RelativePath);
            return new CheckBox
            {
                IsEnabled = c.CanSelectForRestore, Tag = c, Content = Ui.Columns(16, (path, 0), (state, -1)),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
        }).ToArray();
        var list = new ListView { SelectionMode = ListViewSelectionMode.None };
        var search = new TextBox { PlaceholderText = L.T("ファイル名で絞り込む") };
        var deleted = changes.Count(c => c.Action == "削除済み・バックアップ保持");
        var deletedOnly = new CheckBox { Content = L.F($"削除したファイルだけ（{deleted}件）"), MinWidth = 0 };
        // Searching a folder name and checking everything shown restores a whole folder.
        CheckBox[] Visible() => boxes.Where(b => b.Tag is FileChange row
            && row.RelativePath.Contains(search.Text, StringComparison.OrdinalIgnoreCase)
            && (deletedOnly.IsChecked != true || row.Action == "削除済み・バックアップ保持")).ToArray();
        void Filter()
        {
            list.Items.Clear();
            foreach (var box in Visible()) list.Items.Add(box);
        }
        search.TextChanged += (_, _) => Filter();
        deletedOnly.Click += (_, _) => Filter();
        var more = new MenuFlyout();
        void Choose(string text, bool value)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) =>
            {
                foreach (var box in Visible())
                    if (box.Tag is FileChange { CanSelectForRestore: true }) box.IsChecked = value;
            };
            more.Items.Add(item);
        }
        Choose(L.T("表示中をすべて選ぶ"), true);
        Choose(L.T("表示中の選択を外す"), false);
        var menu = new Button { Content = Ui.Icon("\uE712", 16), Flyout = more };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(menu, "RestoreViewMenu");
        Filter();

        var input = session.Profile.BackupDirectory;
        var from = Ui.Text(L.T("取り出し元: ") + input, "Sub");
        var change = Ui.Link(L.T("取り出し元を変える"), () => window.Run(async () =>
        {
            if (await window.PickFolderAsync() is not { } path) return;
            input = path;
            from.Text = L.T("取り出し元: ") + input;
        }));
        var apply = Ui.Button(L.T("チェックしたファイルを確認"), () => window.Run(async () =>
        {
            var paths = boxes.Where(b => b.IsChecked == true).Select(b => (FileChange)b.Tag)
                .Where(c => c.CanSelectForRestore).Select(c => c.RelativePath).ToArray();
            if (paths.Length == 0) throw new SafetyException(L.T("戻すファイルにチェックを付けてください。"));
            var plan = await Task.Run(() => session.Engine.PrepareRestoreAsync(paths, input));
            if (!await window.AskAsync(L.F($"{paths.Length}件を戻します。大丈夫ですか？"), Review(plan), L.T("退避して戻す"))) return;
            var receipt = await Task.Run(() => session.Engine.ApplyRestoreAsync(plan));
            window.Model.Write(L.F($"{session.Name}: 復元前のファイル: {receipt.OriginalDirectory}"));
            await window.AlertAsync(L.T("戻しました"), L.F($"{paths.Length}件を戻しました。\nほかに戻すものがなければ「復元を終える」を押してください。"));
            await ShowAsync(window, session);
        }), accent: true);
        var finish = Ui.Button(L.T("復元を終える"), () => window.Run(() => FinishAsync(window, session)));
        var back = Ui.Button(L.T("あとで続ける"), window.ShowHome);

        var grid = new Grid { Padding = new Thickness(32, 12, 32, 20), RowSpacing = 10, MaxWidth = 760 };
        UIElement[] rows =
        [
            Ui.Heading(session, Ui.Text(L.F($"{session.FolderName}: 戻すファイルにチェックしてください"), "Title")),
            Ui.Text(L.T("前の版は、同期サービスのバージョン履歴（OneDrive など）でコピー先を戻してから選びます。"), "Sub"),
            Ui.Columns(8, (search, 0), (deletedOnly, -1), (menu, -1)), Ui.Card(list), Ui.Columns(8, (from, 0), (change, -1)),
            Ui.Columns(8, (back, -1), (new Grid(), 0), (finish, -1), (apply, -1))
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)rows[i], i);
            grid.Children.Add(rows[i]);
        }
        window.Show(grid);
    }

    /// <summary>One prepared restore from history or a snapshot, with the same confirmation and recovery copies.</summary>
    internal static async Task ApplyPreparedAsync(MainWindow window, FolderSession session, Func<Task<RestorePlan>> prepare)
    {
        var receipt = await session.ApplyPreparedAsync(async () =>
        {
            var plan = await Task.Run(prepare);
            return await window.AskAsync(L.F($"{plan.Items.Count}件を戻します。大丈夫ですか？"), Review(plan), L.T("退避して戻す"))
                ? plan : null;
        });
        if (receipt == null) return;
        window.Model.Write(L.F($"{session.Name}: 復元前のファイル: {receipt.OriginalDirectory}"));
        if (receipt.Warning is { } warning) await window.AlertAsync(L.T("戻しました"), warning);
        await FinishAsync(window, session);
    }

    // The engine describes what a copy would do; here the question is how the two sides differ.
    private static string Label(string action) => action switch
    {
        "一致" => L.T("同じ"),
        "更新" => L.T("内容が違う"),
        "新規コピー" => L.T("コピー先にない"),
        "削除済み・バックアップ保持" => L.T("パソコンから削除済み"),
        "対象外・バックアップ保持" => L.T("コピーの対象外"),
        _ => L.T("コピー先が変更されている")
    };

    internal static UIElement Review(RestorePlan plan)
    {
        var panel = Ui.Stack(10);
        void Group(string title, IEnumerable<RestoreItem> items)
        {
            var names = items.Select(i => i.RelativePath).ToArray();
            if (names.Length == 0) return;
            panel.Children.Add(Ui.Stack(2, Ui.Text(L.F($"{title}（{names.Length}件）"), "BodyStrongTextBlockStyle"),
                Ui.Text(string.Join('\n', names), "Sub")));
        }
        Group(L.T("今の内容を置き換える"), plan.Items.Where(i => i.OriginalHash != null && i.OriginalHash != i.StagedHash));
        Group(L.T("なくなっているファイルを戻す"), plan.Items.Where(i => i.OriginalHash == null));
        Group(L.T("内容は同じ（変わりません）"), plan.Items.Where(i => i.OriginalHash == i.StagedHash));
        panel.Children.Add(Ui.Text(L.T("今のファイルは、戻す前にこのパソコンへ退避します。"), "Sub"));
        return new ScrollViewer { Content = panel, MaxHeight = 360 };
    }

    internal static async Task FinishAsync(MainWindow window, FolderSession session)
    {
        // A restore that stopped partway stays open until its result has been looked at.
        foreach (var stopped in session.Engine.Status.PendingRestores)
        {
            if (!await window.AskAsync(L.T("途中で止まった復元があります"),
                    L.F($"{stopped.Total}件中{stopped.Applied}件を戻したところで止まりました。作業元のファイルを確認してください。\n\n復元の記録: {stopped.ReceiptPath}"),
                    L.T("確認した"))) return;
            await session.Engine.ConfirmPartialRestoreAsync(stopped);
        }
        try { await Task.Run(() => session.Engine.CompleteRestoreAsync()); }
        catch (DestinationChangedException error)
        {
            if (!await window.AskAsync(L.T("コピー先に違いがあります"), L.F($"{error.Message}\n\nパソコンの内容を正として終了しますか？\nコピー先にある内容は、退避してから上書きします。"), L.T("終了する"))) return;
            var folder = await Task.Run(() => session.Engine.PreserveDestinationAndReconcileAsync());
            window.Model.Write(L.T("コピー先の変更の退避先: ") + folder);
        }
        if (Directory.Exists(session.Profile.BackupDirectory) && await window.AskAsync(L.T("復元を終えました"), L.T("バックアップを再開しますか？"), L.T("再開する"), L.T("あとで"))) await session.StartAsync();
        window.ShowHome();
    }
}
