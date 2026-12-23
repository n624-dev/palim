using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Palim.Core;

namespace Palim.App;

/// <summary>Choosing folders and files, with "is this backup right?" answered on the same screen.</summary>
internal static class FolderView
{
    public static void Add(MainWindow window) => Show(window, null);
    public static void Edit(MainWindow window, FolderSession session) => Show(window, session);
    public static void AddDestination(MainWindow window, FolderSession session) => Show(window, null, session);

    private static void Show(MainWindow window, FolderSession? existing, FolderSession? from = null)
    {
        var editing = existing != null;
        var filter = (existing ?? from)?.Profile.Filter ?? new FileFilter { ExcludedFolders = FileFilter.DefaultExcludedFolders };
        var first = window.Model.Sessions.Count == 0;
        var oneDrive = Environment.GetEnvironmentVariable("OneDriveCommercial") ?? Environment.GetEnvironmentVariable("OneDrive");

        var source = new TextBox { PlaceholderText = L.T(@"例: C:\Users\you\Documents\project"), IsReadOnly = editing || from != null, Text = (existing ?? from)?.Profile.SourceDirectory ?? "" };
        var destination = new TextBox { PlaceholderText = L.T("コピー先にする新しいフォルダー（OneDrive の中など）"), IsReadOnly = editing, Text = existing?.Profile.BackupDirectory ?? "" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(source, "SourcePath");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(destination, "DestinationPath");
        var suggested = "";
        source.TextChanged += (_, _) =>
        {
            // Suggest a destination named after the source until the user types their own.
            if (editing || string.IsNullOrWhiteSpace(oneDrive) || (destination.Text.Length > 0 && destination.Text != suggested)) return;
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source.Text));
            suggested = name.Length == 0 ? "" : Path.Combine(oneDrive, first ? "Palim" : "Palim-" + name);
            destination.Text = suggested;
        };

        var mode = new RadioButtons { MaxColumns = 3 };
        foreach (var choice in new[] { L.T("すべて"), L.T("これを除く"), L.T("これだけ") }) mode.Items.Add(choice);
        mode.SelectedIndex = (int)filter.Mode;
        var extensions = new TextBox { Header = L.T("拡張子（空白で区切る）"), PlaceholderText = L.T("例: .exe .o"), Text = string.Join(' ', filter.Extensions) };
        var folders = new TextBox { Header = L.T("いつも除くフォルダー名（空白で区切る）"), Text = string.Join(' ', filter.ExcludedFolders) };
        var presets = FileFilter.Presets
            .Select(p => new CheckBox { Content = p.Name, Tag = p.Id, IsChecked = filter.EnabledPresets.Contains(p.Id) }).ToArray();
        var gitignore = new CheckBox { Content = L.T(".gitignore に従う"), IsChecked = filter.UseGitIgnore };
        var maxSize = new NumberBox
        {
            Header = L.T("サイズの上限（MB、空欄は無制限）"), Minimum = 1, Maximum = 1_000_000_000,
            Value = filter.MaxFileSizeBytes is { } limit ? limit / 1048576.0 : double.NaN
        };
        static string[] Split(string text) => text.Split([' ', ',', '、', '　', ';'], StringSplitOptions.RemoveEmptyEntries);
        FileFilter Current() => new()
        {
            Mode = (FilterMode)Math.Max(0, mode.SelectedIndex),
            Extensions = Split(extensions.Text).Select(FileFilter.NormalizeExtension).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ExcludedFolders = Split(folders.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            EnabledPresets = presets.Where(p => p.IsChecked == true).Select(p => (string)p.Tag).ToArray(),
            UseGitIgnore = gitignore.IsChecked == true,
            MaxFileSizeBytes = double.IsNaN(maxSize.Value) ? null : (long)(maxSize.Value * 1048576)
        };

        // The extensions that actually exist in the source, so they can be picked instead of typed.
        var chips = new ItemsRepeater { Layout = new UniformGridLayout { MinItemWidth = 116, MinColumnSpacing = 8, MinRowSpacing = 8, ItemsStretch = UniformGridLayoutItemsStretch.Fill } };
        var found = Ui.Stack(6, Ui.Text(L.T("このフォルダーにある拡張子（クリックで選ぶ）")), chips);
        found.Visibility = Visibility.Collapsed;

        void Toggle(string extension)
        {
            var list = Current().Extensions.ToList();
            if (list.RemoveAll(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase)) == 0) list.Add(extension);
            if (mode.SelectedIndex == (int)FilterMode.All) mode.SelectedIndex = (int)FilterMode.Exclude;
            extensions.Text = string.Join(' ', list);
        }

        void ShowExtensions(SourceSummary counted, FileFilter chosen)
        {
            var folderRule = new FileFilter { ExcludedFolders = chosen.ExcludedFolders };
            chips.ItemsSource = counted.Included.Concat(counted.Excluded).Where(folderRule.Includes)
                .GroupBy(f => Path.GetExtension(f).ToLowerInvariant())
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
                {
                    var extension = g.Key;
                    // A name without an extension, or one the space separated box cannot hold, is only counted.
                    var selectable = extension.Length > 0 && Split(extension).Length == 1 && Split(extension)[0] == extension;
                    var chip = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
                    {
                        Content = (extension.Length > 0 ? extension : L.T(L.T("拡張子なし"))) + $"  {g.Count()}",
                        HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = selectable,
                        IsChecked = chosen.Mode != FilterMode.All && chosen.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
                    };
                    chip.Click += (_, _) => Toggle(extension);
                    return chip;
                }).ToArray();
            found.Visibility = counted.Included.Count + counted.Excluded.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var copied = new InfoBar { IsOpen = true, IsClosable = false };
        var skipped = new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Visibility = Visibility.Collapsed };
        var title = Ui.Text("", "Title", center: true);
        var confirm = Ui.Button(editing ? L.T("この内容で保存") : L.T("この内容で始める"), () => { }, accent: true);
        confirm.MinWidth = 200;
        SourceSummary? summary = null;
        var takeover = false;
        var version = 0;

        async void Recount()
        {
            var mine = ++version;
            summary = null;
            takeover = false;
            confirm.Content = editing ? L.T("この内容で保存") : L.T("この内容で始める");
            confirm.IsEnabled = false;
            var ready = source.Text.Trim().Length > 0 && destination.Text.Trim().Length > 0;
            title.Text = ready ? L.T("このバックアップで大丈夫ですか？") : L.T("どのフォルダーをバックアップしますか？");
            extensions.Visibility = mode.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
            skipped.Visibility = Visibility.Collapsed;
            copied.Severity = InfoBarSeverity.Informational;
            copied.Title = ready ? L.T("ファイルを数えています…") : L.T("2つのフォルダーを指定すると、コピーする内容を確認できます。");
            if (!ready) { found.Visibility = Visibility.Collapsed; return; }
            await Task.Delay(400); // Wait for typing to settle.
            if (mine != version) return;
            try
            {
                var (origin, to, chosen) = (source.Text, destination.Text, Current());
                var (counted, existingFiles, owned) = await Task.Run(() =>
                {
                    var proposed = editing ? null : window.Model.Catalog.Propose(origin, to, chosen);
                    var result = SourceSummary.Read(origin, chosen);
                    var occupied = !editing && Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any();
                    // A destination another PC (or a forgotten entry) wrote to can be taken over.
                    var other = proposed != null && window.Model.Catalog.DetectTakeover(to) is { } owner && owner.ProfileId != proposed.Id;
                    return (result, occupied, other);
                });
                if (mine != version) return;
                summary = counted;
                ShowExtensions(counted, chosen);
                copied.Severity = counted.Included.Count == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
                copied.Title = L.F($"コピーする: {counted.Included.Count}ファイル（{Size(counted.IncludedBytes)}）");
                copied.Message = existingFiles ? L.T("コピー先は空ではありません。同じ名前で内容が違うファイルがあると、上書きせずに中止します。")
                    : editing ? L.T("対象から外したファイルのコピーは、削除せずに残します。") : "";
                skipped.Visibility = counted.Excluded.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                skipped.Title = L.F($"コピーしない: {counted.Excluded.Count}ファイル");
                confirm.IsEnabled = counted.Included.Count > 0;
                if (owned)
                {
                    takeover = confirm.IsEnabled = true;
                    confirm.Content = L.T("バックアップを引き継ぐ");
                    copied.Severity = InfoBarSeverity.Warning;
                    copied.Title = L.T("このコピー先は別のバックアップで使われていました。");
                    copied.Message = "";
                }
            }
            catch (Exception error)
            {
                if (mine != version) return;
                copied.Severity = InfoBarSeverity.Error;
                copied.Title = CopyError.Describe(error, location: CopyLocation.Source);
                copied.Message = "";
            }
        }

        var included = Ui.Link(L.T("一覧を見る"), async () => { if (summary != null) await window.ShowListAsync(L.T("コピーするファイル"), summary.Included); });
        var excluded = Ui.Link(L.T("一覧を見る"), async () => { if (summary != null) await window.ShowListAsync(L.T("コピーしないファイル"), summary.Excluded); });
        copied.ActionButton = included;
        skipped.ActionButton = excluded;

        source.TextChanged += (_, _) => Recount();
        destination.TextChanged += (_, _) => Recount();
        extensions.TextChanged += (_, _) => Recount();
        folders.TextChanged += (_, _) => Recount();
        mode.SelectionChanged += (_, _) => Recount();
        foreach (var box in presets.Append(gitignore)) box.Click += (_, _) => Recount();
        maxSize.ValueChanged += (_, _) => Recount();

        Border FolderCard(string label, TextBox input)
        {
            var browse = Ui.Button(L.T("参照"), () => window.Run(async () => { if (await window.PickFolderAsync() is { } path) input.Text = path; }));
            browse.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            return Ui.Card(Ui.Stack(6, Ui.Text(label, "Sub"), Ui.Columns(8, (input, 0), (browse, -1))));
        }

        confirm.Click += (_, _) => window.Run(async () =>
        {
            if (takeover)
            {
                await TakeOverAsync(window, source.Text, destination.Text, Current());
                return;
            }
            if (editing) await existing!.ChangeFilterAsync(Current());
            else await window.Model.AddAsync(source.Text, destination.Text, Current());
            window.ShowHome();
        });
        var back = Ui.Button(L.T("戻る"), window.ShowHome);
        back.MinWidth = 120;
        var buttons = Ui.Row(12, back, confirm);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        var choose = new Expander
        {
            Header = L.T("コピーするファイルの指定"), IsExpanded = editing,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = Ui.Stack(10, [mode, extensions, folders, .. presets, gitignore, maxSize, found])
        };
        var arrow = Ui.Icon("\uE74B", 18);
        window.Show(Ui.Scroll(Ui.Stack(10, title, FolderCard(L.T("このPC"), source), arrow,
            FolderCard(L.T("コピー先"), destination), choose, copied, skipped, buttons), 600));
        Recount();
    }

    private static async Task TakeOverAsync(MainWindow window, string source, string destination, FileFilter filter)
    {
        var catalog = window.Model.Catalog;
        var preview = await catalog.PreviewTakeoverAsync(source, destination, filter);
        if (preview.Conflicts.Count > 0)
        {
            await window.ShowListAsync(L.T("内容が違うため引き継げません"), preview.Conflicts);
            // The missing files can still be brought back; ownership stays where it is.
            if (preview.ToRestore.Count > 0 && await window.AskAsync(L.T("ないファイルだけ戻しますか？"),
                    L.F($"{preview.ToRestore.Count} 件を作業元へ戻します。引き継ぎはしません。"), L.T("戻す")))
                await catalog.ApplyTakeoverAsync(preview, true);
            return;
        }
        if (!await window.AskAsync(L.T("このバックアップを引き継ぎますか？"),
                L.F($"{preview.ToRestore.Count} 件を作業元へ戻します。同じ内容のファイルは {preview.Identical.Count} 件です。元のPCからのコピーは止めてください。"),
                L.T("引き継ぐ"))) return;
        var profile = await catalog.ApplyTakeoverAsync(preview, preview.ToRestore.Count > 0)
            ?? throw new SafetyException(L.T("引き継ぎの確認後に変更がありました。もう一度確認してください。"));
        await window.Model.Attach(profile).StartAsync();
        window.ShowHome();
    }

    internal static string Size(long bytes) => bytes == 0 ? "0 KB" : bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} KB"
        : bytes < 1024L * 1024 * 1024 ? $"{bytes / 1048576.0:0.0} MB" : $"{bytes / 1073741824.0:0.0} GB";
}
