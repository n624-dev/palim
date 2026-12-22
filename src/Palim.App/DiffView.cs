using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>The preserved version against the file as it is now, line by line.</summary>
internal static class DiffView
{
    // Kept while an external program may still be reading them.
    private static DiffCopies? copies;

    public static async Task ShowAsync(MainWindow window, FolderSession session, HistoryEntry entry)
    {
        var past = session.Engine.GetPreservedPath(entry) ?? throw new SafetyException(L.T("退避した履歴ファイルが見つかりません。"));
        var current = PathSafety.Resolve(session.Profile.SourceDirectory, entry.RelativePath);
        if (!File.Exists(current)) throw new SafetyException(L.T("このファイルは今はありません。"));
        var diff = await FileDiff.CompareAsync(past, current);
        if (!string.Equals(diff.Past.Hash, entry.PreservedHash, StringComparison.OrdinalIgnoreCase))
            throw new SafetyException(L.T("退避した内容が壊れているため、比較できません。"));

        FrameworkElement body;
        if (diff.Past.Kind != DiffFileKind.Text || diff.Current.Kind != DiffFileKind.Text)
            body = Ui.Card(Ui.Stack(8,
                Ui.Text(diff.Past.Hash == diff.Current.Hash ? L.T("同じ内容です") : L.T("内容が違います"), "BodyStrongTextBlockStyle"),
                Side(L.T("過去"), diff.Past), Side(L.T("現在"), diff.Current)));
        else
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.None };
            foreach (var line in diff.Lines)
            {
                var mark = line.Kind switch { DiffLineKind.Added => "+", DiffLineKind.Removed => "−", _ => " " };
                var text = Ui.Text($"{line.PastNumber,5} {line.CurrentNumber,5}  {mark} {line.Text}",
                    line.Kind switch { DiffLineKind.Added => "Added", DiffLineKind.Removed => "Removed", _ => null });
                text.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
                list.Items.Add(text);
            }
            body = Ui.Card(list);
        }

        var open = Ui.Button(L.T("メモ帳で2つとも開く"), () => window.Run(async () =>
        {
            copies?.Dispose();
            copies = await DiffCopies.CreateAsync(past, current);
            foreach (var path in new[] { copies.PastPath, copies.CurrentPath })
                Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } });
        }));
        open.Visibility = diff.Past.Kind == DiffFileKind.Text ? Visibility.Visible : Visibility.Collapsed;

        var grid = new Grid { Padding = new Thickness(32, 12, 32, 20), RowSpacing = 10, MaxWidth = 960 };
        UIElement[] rows =
        [
            Ui.Text(entry.RelativePath, "Title"), body,
            Ui.Columns(8, (Ui.Button(L.T("戻る"), () => HistoryView.Open(window, session)), -1), (new Grid(), 0), (open, -1))
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)rows[i], i);
            grid.Children.Add(rows[i]);
        }
        window.Show(grid);
    }

    private static TextBlock Side(string name, DiffFile file) =>
        Ui.Text($"{name}: {FolderView.Size(file.Length)} ・ {file.LastWriteTimeUtc.ToLocalTime():yyyy/MM/dd H:mm}", "Sub");
}
