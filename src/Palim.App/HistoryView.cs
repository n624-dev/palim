using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>What changed when, newest first, and a way back to the preserved version.</summary>
internal static class HistoryView
{
    private const int Page = 500;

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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(more, "HistoryViewMenu");

        var shown = Page;
        var next = Ui.Link(L.T("さらに表示"), () => { });
        void Filter()
        {
            var found = entries.Where(e => e.RelativePath.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.Items.Clear();
            foreach (var entry in found.Take(shown))
            {
                var row = Ui.Columns(16, (Ui.Text(entry.TimeUtc.ToLocalTime().ToString("yyyy/MM/dd H:mm"), "Sub"), 130),
                    (Ui.Text(entry.RelativePath), 0), (Ui.Text(Label(entry.Kind), "Sub"), -1));
                list.Items.Add(new ListViewItem { Content = row, Tag = entry, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
            next.Visibility = found.Length > shown ? Visibility.Visible : Visibility.Collapsed;
            title.Text = found.Length > shown
                ? L.F($"{session.FolderName} の履歴（{found.Length}件中 新しい{shown}件）")
                : L.F($"{session.FolderName} の履歴（{found.Length}件）");
            restore.IsEnabled = compare.IsEnabled = false;
        }

        search.TextChanged += (_, _) => { shown = Page; Filter(); };
        next.Click += (_, _) => { shown += Page; Filter(); };
        list.SelectionChanged += (_, _) =>
        {
            var chosen = Chosen();
            // An update preserves what was there before it, so say that instead of "this version".
            restore.Content = chosen?.PreservesPreviousVersion == true ? L.T("変更前に戻す") : L.T("この版に戻す");
            try { restore.IsEnabled = chosen != null && session.Engine.GetPreservedPath(chosen) != null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                restore.IsEnabled = false;
            }
            compare.IsEnabled = restore.IsEnabled;
        };
        restore.Click += (_, _) => window.Run(async () =>
        {
            if (Chosen() is { } entry)
                await RestoreView.ApplyPreparedAsync(window, session, () => session.Engine.PrepareHistoryRestoreAsync(entry));
        });
        Filter();

        var grid = new Grid { Padding = new Thickness(32, 12, 32, 20), RowSpacing = 10, MaxWidth = 860 };
        UIElement[] rows = [Ui.Heading(session, title), search, Ui.Card(list), Ui.Columns(8, (Ui.Button(L.T("戻る"), window.ShowHome), -1), (new Grid(), 0), (next, -1), (more, -1), (restore, -1))];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)rows[i], i);
            grid.Children.Add(rows[i]);
        }
        window.Show(grid);
    });

    private static string Label(HistoryKind kind) => kind switch
    {
        HistoryKind.Added => L.T("追加"),
        HistoryKind.Updated => L.T("更新"),
        HistoryKind.DeletedAtSource => L.T("削除"),
        HistoryKind.Restored => L.T("復元"),
        _ => L.T("再同期")
    };
}
