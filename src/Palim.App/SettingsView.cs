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

        var autostart = new ToggleSwitch { Header = L.T("Windows の起動時に自動で常駐する") };
        try { autostart.IsOn = Autostart.IsEnabled(); }
        catch (Exception error) { window.Model.Write(L.T("自動起動の設定を確認できません: ") + error.Message); }
        autostart.Toggled += (_, _) => window.Run(() => { Autostart.Set(autostart.IsOn); return Task.CompletedTask; });

        window.Show(Ui.Scroll(Ui.Stack(14, Ui.Text(L.T("設定"), "Title"), Ui.Card(layout), Ui.Card(autostart),
            Ui.Button(L.T("戻る"), window.ShowHome))));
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
