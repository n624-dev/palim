using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>What changed when, newest first, and a way back to the preserved version.</summary>
internal static class HistoryView
{
    private const int Shown = 500;

    public static void Open(MainWindow window, FolderSession session) => window.Run(async () =>
    {
        var entries = await Task.Run(() => session.Engine.ReadHistoryAsync());
        var title = Ui.Text("", "Title");
        var search = new TextBox { PlaceholderText = L.T("ファイル名で絞り込む") };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var restore = Ui.Button(L.T("この版に戻す"), () => { }, accent: true);
        HistoryEntry? Chosen() => (list.SelectedItem as ListViewItem)?.Tag as HistoryEntry;
        var compare = new MenuFlyoutItem { Text = L.T("現在と比較"), IsEnabled = false };
        compare.Click += (_, _) => window.Run(async () =>
        {
            if (Chosen() is { } entry) await DiffView.ShowAsync(window, session, entry);
        });
        var more = new Button { Content = Ui.Icon("\uE712", 16), Flyout = new MenuFlyout { Items = { compare } } };

        void Filter()
        {
            var found = entries.Where(e => e.RelativePath.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.Items.Clear();
            foreach (var entry in found.Take(Shown))
            {
                var row = Ui.Columns(16, (Ui.Text(entry.TimeUtc.ToLocalTime().ToString("yyyy/MM/dd H:mm"), "Sub"), 130),
                    (Ui.Text(entry.RelativePath), 0), (Ui.Text(Label(entry.Kind), "Sub"), -1));
                list.Items.Add(new ListViewItem { Content = row, Tag = entry, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
            title.Text = found.Length > Shown
                ? L.F($"{session.Name} の履歴（{found.Length}件中 新しい{Shown}件）")
                : L.F($"{session.Name} の履歴（{found.Length}件）");
            restore.IsEnabled = compare.IsEnabled = false;
        }

        search.TextChanged += (_, _) => Filter();
        list.SelectionChanged += (_, _) =>
        {
            var chosen = Chosen();
            // An update preserves what was there before it, so say that instead of "this version".
            restore.Content = chosen?.Kind == HistoryKind.Updated ? L.T("変更前に戻す") : L.T("この版に戻す");
            try { restore.IsEnabled = chosen != null && session.Engine.GetPreservedPath(chosen) != null; }
            catch (IOException) { restore.IsEnabled = false; }
            compare.IsEnabled = restore.IsEnabled;
        };
        restore.Click += (_, _) => window.Run(async () =>
        {
            if (Chosen() is { } entry) await RestoreAsync(window, session, entry);
        });
        Filter();

        var grid = new Grid { Padding = new Thickness(32, 12, 32, 20), RowSpacing = 10, MaxWidth = 860 };
        UIElement[] rows = [title, search, Ui.Card(list), Ui.Columns(8, (Ui.Button(L.T("戻る"), window.ShowHome), -1), (new Grid(), 0), (more, -1), (restore, -1))];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)rows[i], i);
            grid.Children.Add(rows[i]);
        }
        window.Show(grid);
    });

    private static async Task RestoreAsync(MainWindow window, FolderSession session, HistoryEntry entry)
    {
        var running = session.IsRunning;
        var entered = session.Status?.Mode != BackupMode.Restoring;
        await session.BeginRestoreAsync();
        var applied = false;
        try
        {
            var plan = await Task.Run(() => session.Engine.PrepareHistoryRestoreAsync(entry));
            if (!await window.AskAsync(L.F($"{plan.Items.Count}件を戻します。大丈夫ですか？"), RestoreView.Review(plan), L.T("退避して戻す"))) return;
            var receipt = await Task.Run(() => session.Engine.ApplyRestoreAsync(plan));
            applied = true;
            window.Model.Write(L.F($"{session.Name}: 復元前のファイル: {receipt.OriginalDirectory}"));
        }
        finally
        {
            // Cancelling leaves the folder as it was.
            if (!applied && entered)
            {
                await Task.Run(() => session.Engine.CompleteRestoreAsync());
                if (running) await session.StartAsync();
            }
        }
        await RestoreView.FinishAsync(window, session);
    }

    private static string Label(HistoryKind kind) => kind switch
    {
        HistoryKind.Added => L.T("追加"),
        HistoryKind.Updated => L.T("更新"),
        HistoryKind.DeletedAtSource => L.T("削除"),
        HistoryKind.Restored => L.T("復元"),
        _ => L.T("再同期")
    };
}
