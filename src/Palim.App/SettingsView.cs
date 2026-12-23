using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Palim.Core;

namespace Palim.App;

internal static class SettingsView
{
    public static void Settings(MainWindow window)
    {
        var layout = new RadioButtons { Header = L.T("画面の形") };
        string[] keys = ["A", "B", "C"];
        foreach (var label in new[] { L.T("ひと目型"), L.T("一覧型"), L.T("設定アプリ型") }) layout.Items.Add(label);
        layout.SelectedIndex = Math.Max(0, Array.IndexOf(keys, window.Model.Ui.Layout));
        layout.SelectionChanged += (_, _) => { if (layout.SelectedIndex >= 0) window.Model.SetLayout(keys[layout.SelectedIndex]); };

        var autostart = new ToggleSwitch { Header = L.T("Windows の起動時に自動で常駐する"), OnContent = L.T("オン"), OffContent = L.T("オフ") };
        try { autostart.IsOn = Autostart.IsEnabled(); }
        catch (Exception error) { window.Model.Write(L.T("自動起動の設定を確認できません: ") + error.Message); }
        autostart.Toggled += (_, _) => window.Run(() => { Autostart.Set(autostart.IsOn); return Task.CompletedTask; });

        var sensitivity = new ComboBox { Header = L.T("大量の変更の検知"), MinWidth = 200 };
        foreach (var label in new[] { L.T("オフ"), L.T("低"), L.T("普通"), L.T("高") }) sensitivity.Items.Add(label);
        sensitivity.SelectedIndex = (int)window.Model.Catalog.MassChangeSensitivity;
        sensitivity.SelectionChanged += (_, _) => window.Run(() =>
        {
            window.Model.Catalog.MassChangeSensitivity = (MassChangeSensitivity)sensitivity.SelectedIndex;
            return Task.CompletedTask;
        });

        var mcp = new ComboBox { Header = L.T("AI（MCP）に許可する操作"), MinWidth = 200 };
        foreach (var label in new[] { L.T("読み取り"), L.T("読み取りと書き込み"), L.T("読み取り・書き込み・実行") }) mcp.Items.Add(label);
        mcp.SelectedIndex = (int)window.Model.Catalog.McpPermission;
        mcp.SelectionChanged += (_, _) =>
        {
            if (mcp.SelectedIndex == (int)window.Model.Catalog.McpPermission) return;
            window.Run(() =>
            {
                // A failed save must not leave the box showing a restriction that is not in force.
                try { window.Model.Catalog.McpPermission = (McpPermission)mcp.SelectedIndex; }
                finally { mcp.SelectedIndex = (int)window.Model.Catalog.McpPermission; }
                return Task.CompletedTask;
            });
        };

        // The items follow the order of InUseWarning.
        var inUse = new ComboBox { Header = L.T("使用中のファイルの警告"), MinWidth = 200 };
        foreach (var label in new[] { L.T("すぐに警告"), L.T("1時間後"), L.T("8時間後"), L.T("24時間後（初期値）"), L.T("3日後"), L.T("警告しない") })
            inUse.Items.Add(label);
        inUse.SelectedIndex = (int)window.Model.Catalog.InUseWarning;
        inUse.SelectionChanged += (_, _) => window.Run(() =>
        {
            window.Model.Catalog.InUseWarning = (InUseWarning)inUse.SelectedIndex;
            return Task.CompletedTask;
        });

        window.Show(Ui.Scroll(Ui.Stack(14, Ui.Text(L.T("設定"), "Title"), Ui.Card(layout), Ui.Card(autostart),
            Ui.Card(sensitivity), Ui.Card(inUse), Ui.Card(Retention(window)), Ui.Card(mcp),
            Ui.Button(L.T("戻る"), window.ShowHome))));
    }

    private static FrameworkElement Retention(MainWindow window)
    {
        int?[] choices = [null, 90, 60, 30];
        var days = new ComboBox { Header = L.T("退避データの保持期間"), MinWidth = 200 };
        foreach (var label in new[] { L.T("無期限"), L.T("90日"), L.T("60日"), L.T("30日") }) days.Items.Add(label);
        var size = new NumberBox { Header = L.T("フォルダーごとの容量の上限（GB、空欄は無制限）"), Minimum = 1, Maximum = 1_000_000 };
        var reverting = false;

        void Load()
        {
            var current = window.Model.Catalog.Retention;
            reverting = true;
            days.SelectedIndex = Math.Max(0, Array.IndexOf(choices, current.Days));
            size.Value = current.MaxBytes is { } bytes ? bytes / 1073741824.0 : double.NaN;
            reverting = false;
        }

        void Apply()
        {
            if (reverting || days.SelectedIndex < 0) return;
            var settings = new RetentionSettings(choices[days.SelectedIndex],
                double.IsNaN(size.Value) ? null : (long)(size.Value * 1073741824));
            if (settings == window.Model.Catalog.Retention) return;
            window.Run(async () =>
            {
                // Deleting preserved data cannot be undone, so ask before a setting that would.
                var count = 0;
                long bytes = 0;
                foreach (var session in window.Model.Sessions.Where(s => s.Status != null).ToArray())
                {
                    var preview = await Task.Run(() => session.Engine.PreviewRetentionAsync(settings));
                    count += preview.DeleteCount;
                    bytes += preview.DeleteBytes;
                }
                // A folder that cannot be opened now cannot be counted, so ask in that case too.
                var unknown = window.Model.Sessions.Any(s => s.Status == null)
                    && (settings.Days != null || settings.MaxBytes != null);
                if ((count > 0 || unknown) && !await window.AskAsync(L.T("古い退避データを削除しますか？"),
                        unknown ? L.F($"{count} 件（{FolderView.Size(bytes)}）と、開けないフォルダーの古い退避データが削除されます。元に戻せません。")
                            : L.F($"{count} 件（{FolderView.Size(bytes)}）が削除されます。元に戻せません。"), L.T("削除する")))
                {
                    Load();
                    return;
                }
                window.Model.Catalog.SetRetention(settings);
            });
        }

        Load();
        days.SelectionChanged += (_, _) => Apply();
        size.ValueChanged += (_, _) => Apply();
        return Ui.Stack(10, days, size);
    }

    public static void Records(MainWindow window)
    {
        var log = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 340, Text = string.Join("\r", window.Model.Log) };
        var panel = Ui.Stack(12, Ui.Text(L.T("記録"), "Title"), log);
        foreach (var session in window.Model.Sessions)
            panel.Children.Add(Ui.Link(L.F($"{session.Name} の退避したファイルを開く"), () => window.Run(() => { AppModel.OpenDirectory(session.Profile.RecoveryDirectory); return Task.CompletedTask; })));
        panel.Children.Add(Ui.Button(L.T("戻る"), window.ShowHome));
        window.Show(Ui.Scroll(panel, 760), () => log.Text = string.Join("\r", window.Model.Log));
    }
}
