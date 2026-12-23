using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>Saved states of one folder: save the current one, or go back to an earlier one.</summary>
internal static class SnapshotView
{
    public static void Open(MainWindow window, FolderSession session) => window.Run(() => ShowAsync(window, session));

    private static async Task ShowAsync(MainWindow window, FolderSession session)
    {
        var found = await Task.Run(() => session.Engine.ListSnapshotsWithDiagnosticsAsync());
        var snapshots = found.Snapshots.OrderByDescending(s => s.CreatedUtc).ToArray();
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        foreach (var snapshot in snapshots)
        {
            var row = Ui.Columns(16, (Ui.Text(snapshot.CreatedUtc.ToLocalTime().ToString("yyyy/MM/dd H:mm"), "BodyStrongTextBlockStyle"), 0),
                (Ui.Text(L.F($"{snapshot.Files.Count}ファイル ・ {FolderView.Size(snapshot.Files.Sum(f => f.Length))}")
                    + (snapshot.Skipped.Count > 0 ? " ・ " + L.F($"{snapshot.Skipped.Count}件を除く") : ""), "Sub"), -1));
            list.Items.Add(new ListViewItem { Content = row, Tag = snapshot, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        FolderSnapshot? Chosen() => (list.SelectedItem as ListViewItem)?.Tag as FolderSnapshot;

        var save = Ui.Button(L.T("今の状態を保存"), () => window.Run(async () =>
        {
            try { await Task.Run(() => session.Engine.CreateSnapshotAsync()); }
            catch (SnapshotIncompleteException error)
            {
                var title = error.Files.All(f => f.Cause == PendingCause.InUse)
                    ? L.F($"使用中の{error.Files.Count}件を除いて保存しますか？")
                    : L.F($"読めない{error.Files.Count}件を除いて保存しますか？");
                var names = new ListView
                {
                    ItemsSource = error.Files.Select(f => $"{f.RelativePath} — {f.Reason}").ToArray(),
                    SelectionMode = ListViewSelectionMode.None, Width = 480, Height = 240
                };
                if (!await window.AskAsync(title, names, L.T("除いて保存"))) return;
                await Task.Run(() => session.Engine.CreateSnapshotAsync(skipUnreadable: true));
            }
            await ShowAsync(window, session);
        }), accent: true);
        var restore = Ui.Button(L.T("戻す"), () => window.Run(async () =>
        {
            if (Chosen() is { } snapshot) await RestoreAsync(window, session, snapshot);
        }));
        restore.IsEnabled = false;

        var delete = new MenuFlyoutItem { Text = L.T("削除する"), IsEnabled = false };
        delete.Click += (_, _) => window.Run(async () =>
        {
            if (Chosen() is not { } snapshot || !await window.AskAsync(L.T("このスナップショットを削除しますか？"),
                    L.F($"{snapshot.CreatedUtc.ToLocalTime():yyyy/MM/dd H:mm} の状態を削除します。元に戻せません。"), L.T("削除する"))) return;
            await Task.Run(() => session.Engine.DeleteSnapshotAsync(snapshot.Id));
            await ShowAsync(window, session);
        });
        var skipped = new MenuFlyoutItem { Text = L.T("除いたファイルを見る"), IsEnabled = false };
        skipped.Click += (_, _) => window.Run(async () =>
        {
            if (Chosen() is { } snapshot) await window.ShowListAsync(L.T("除いたファイル"), snapshot.Skipped);
        });
        var change = new MenuFlyoutItem { Text = L.T("保存場所を変更") };
        change.Click += (_, _) => window.Run(async () =>
        {
            if (await window.PickFolderAsync() is not { } path) return;
            await session.ChangeSnapshotLocationAsync(path);
            await ShowAsync(window, session);
        });
        var reset = new MenuFlyoutItem { Text = L.T("このPC内に保存する"), IsEnabled = session.Profile.SnapshotLocation != null };
        reset.Click += (_, _) => window.Run(async () =>
        {
            await session.ChangeSnapshotLocationAsync(null);
            await ShowAsync(window, session);
        });
        var open = new MenuFlyoutItem { Text = L.T("保存場所を開く"), IsEnabled = snapshots.Length > 0 };
        open.Click += (_, _) => window.Run(() => { AppModel.OpenDirectory(session.Engine.SnapshotDirectory); return Task.CompletedTask; });
        var more = new Button { Content = Ui.Icon("", 16), Flyout = new MenuFlyout { Items = { delete, skipped, change, reset, open } } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(more, "SnapshotViewMenu");
        list.SelectionChanged += (_, _) =>
        {
            restore.IsEnabled = delete.IsEnabled = Chosen() != null;
            skipped.IsEnabled = Chosen()?.Skipped.Count > 0;
        };

        var grid = new Grid { Padding = new Thickness(32, 12, 32, 20), RowSpacing = 10, MaxWidth = 760 };
        UIElement[] rows =
        [
            Ui.Heading(session, Ui.Text(L.F($"{session.FolderName} のスナップショット（{snapshots.Length}件）"), "Title")), Ui.Card(list),
            Ui.Columns(8, (Ui.Button(L.T("戻る"), window.ShowHome), -1), (new Grid(), 0), (more, -1), (restore, -1), (save, -1))
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)rows[i], i);
            grid.Children.Add(rows[i]);
        }
        if (found.DamagedManifests.Count > 0)
        {
            var damaged = new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Title = L.F($"読めないスナップショットが{found.DamagedManifests.Count}件あります")
            };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(damaged, rows.Length);
            grid.Children.Add(damaged);
        }
        window.Show(grid);
    }

    private static async Task RestoreAsync(MainWindow window, FolderSession session, FolderSnapshot snapshot)
    {
        var boxes = snapshot.Files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(f => new CheckBox { Content = f.RelativePath, Tag = f.RelativePath, IsChecked = true }).ToArray();
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, Width = 480, Height = 300 };
        foreach (var box in boxes) list.Items.Add(box);
        if (!await window.AskAsync(L.T("戻すファイル"), list, L.T("次へ"))) return;
        var paths = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToArray();
        if (paths.Length == 0) throw new SafetyException(L.T("戻すファイルにチェックを付けてください。"));
        await RestoreView.ApplyPreparedAsync(window, session,
            () => session.Engine.PrepareSnapshotRestoreAsync(snapshot.Id, paths));
    }
}
