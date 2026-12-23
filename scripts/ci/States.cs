using System.Windows.Automation;
using Microsoft.Win32;
using static Palim.Core.L;

partial class Smoke
{
    // Everything the app shows when something is not as usual.
    static void States(string layout, string theme) => WithTheme(theme, () =>
    {
        Seed();
        JsonFiles.Write(Combine(Data, "ui.json"), new { Layout = layout });
        Launch(true);
        Wait("main window", () => (window = WindowOf(resident!.Id)) != 0 && IsWindowVisible(window));
        Check(GetWindowRect(window, out var rect), "Window bounds");
        var area = System.Windows.Forms.Screen.FromHandle(window).WorkingArea;
        Check(rect.X >= area.Left && rect.Y >= area.Top && rect.Width <= area.Right && rect.Height <= area.Bottom, $"Window {rect} outside {area}");
        Activate();
        Resident();
        FilesInUse();
        MissingDestination();
        ChangedDestination();
        ManyChanges();
        TwoDestinations(layout);
        ChangedTheme(theme == "light");
    });

    // Windows can change its colors while the app runs. The window's own buttons must stay visible.
    static void ChangedTheme(bool light)
    {
        (int Background, int Contrast) Look()
        {
            GetWindowRect(window, out var rect);
            using var bitmap = new System.Drawing.Bitmap(130, 24);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(rect.Width - 140, Math.Max(rect.Y, 0) + 6, 0, 0, bitmap.Size); // A maximized window starts above the screen.
            var gray = Enumerable.Range(0, 130).SelectMany(x => Enumerable.Range(0, 24).Select(y => (int)(bitmap.GetPixel(x, y).GetBrightness() * 255))).ToArray();
            return (gray[0], gray.Max() - gray.Min());
        }
        Check(Look().Contrast > 100, $"Window buttons are hard to see at start: {Look()}");
        SetTheme(!light);
        Wait("new colors", () => Look().Background > 128 != light);
        Thread.Sleep(2000);
        Shot("changed-theme");
        Check(Look().Contrast > 100, $"Window buttons are hard to see: {Look()}");
    }

    static void Close() => Click("#CloseButton");

    static void Resident()
    {
        using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        // The switch's own name also says whether it is on.
        void Toggle() => ((TogglePattern)AutomationElement.FromHandle(window)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true))
            .Cast<AutomationElement>().Single(e => e.Current.Name.StartsWith(T("Windows の起動時に自動で常駐する")))
            .GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        Click("設定");
        Find("使用中のファイルの警告", ControlType.ComboBox);
        Toggle();
        Wait("startup registered", () => run.GetValue("Palim") as string == $"\"{Combine(App, "Palim.exe")}\" --background");
        Toggle();
        Wait("startup removed", () => run.GetValue("Palim") == null);
        Click("戻る");

        ((WindowPattern)AutomationElement.FromHandle(window).GetCurrentPattern(WindowPattern.Pattern)).Close();
        Wait("window hidden", () => !IsWindowVisible(window));
        Copies("note.txt", "copied without a window");
        Run(Combine(App, "Palim.exe")); // A second start only shows the first one.
        Wait("window shown again", () => IsWindowVisible(window));
        Activate();
    }

    static void FilesInUse()
    {
        void Warn(string choice)
        {
            Click("設定");
            Click("使用中のファイルの警告", ControlType.ComboBox);
            Click(choice, ControlType.ListItem);
            Click("戻る");
        }
        using (File.Open(Combine(Source, "busy.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Find(string.Format(T("使用中の{0}件は閉じたあとコピーします"), 1));
            Warn("すぐに警告");
            Find("確認が必要です");
            Check(Health() == "NeedsAttention", "No warning");
            Shot("warning");
            Click("保留を見る", ControlType.Button);
            FindText("busy.txt", text => text.Contains("busy.txt"));
            Close();
            Check(Cli("pending", id).EnumerateArray().Single().GetProperty("RelativePath").GetString() == "busy.txt", "Wrong pending list");
            Warn("警告しない");
            Find("すべて最新です");

            Menu("スナップショット");
            Click("今の状態を保存");
            Find(string.Format(T("使用中の{0}件を除いて保存しますか？"), 1));
            Shot("snapshot-skip");
            Click("除いて保存");
            FindText("skipped count", text => text.Contains(string.Format(T("{0}件を除く"), 1)));
            SelectFirst();
            Click("#SnapshotViewMenu");
            Click("除いたファイルを見る");
            FindText("busy.txt", text => text == "busy.txt");
            Shot("snapshot-skipped");
            Close();
            Click("戻る");
        }
        Expect(Combine(Copy, "busy.txt"), "");
    }

    static void MissingDestination()
    {
        var away = Copy + "-away";
        void Move(string from, string to) => Wait("destination moved", () =>
        {
            try { Directory.Move(from, to); return true; }
            catch (IOException) { return false; } // Being compared right now.
            catch (UnauthorizedAccessException) { return false; }
        });
        string Mode() => Cli("status", id)[0].GetProperty("Status").GetProperty("Mode").GetString()!;
        void Continue(string text)
        {
            Move(away, Copy);
            Click("すべて再開");
            Copies("note.txt", text);
            Find("すべて最新です");
        }

        // Nothing to restore from: say so, and stay as before.
        Move(Copy, away);
        Menu("ファイルを戻す");
        Find("処理を中止しました");
        Shot("restore-unavailable");
        Close();
        Check(Mode() == "Running", "Restore mode without a destination");
        Move(away, Copy);
        Copies("note.txt", "back again");
        Find("すべて最新です");

        // Gone while choosing files.
        Menu("ファイルを戻す");
        Find("復元を終える");
        Move(Copy, away);
        Click("復元を終える");
        Find("すべて再開");
        Check(Mode() == "Stopped", "Restore did not end");
        Continue("after ending");

        // Gone before going on with a restore.
        Menu("ファイルを戻す");
        Click("あとで続ける");
        Find("復元の途中です");
        Move(Copy, away);
        Menu("ファイルを戻す");
        Find("コピー先に接続できません");
        Shot("restore-disconnected");
        Click("やめる");
        Find("復元の途中です");
        Check(Mode() == "Restoring", "Restore ended without consent");
        Menu("ファイルを戻す");
        Find("コピー先に接続できません");
        Click("復元を終える");
        Find("すべて再開");
        Check(Mode() == "Stopped", "Restore did not end");
        Continue("after disconnecting");
    }

    static void ChangedDestination()
    {
        File.WriteAllText(Combine(Copy, "note.txt"), "changed elsewhere");
        File.WriteAllText(Combine(Source, "note.txt"), "mine");
        Click("確認して続ける");
        Find("退避して続ける");
        Shot("review");
        Click("退避して続ける");
        Expect(Combine(Copy, "note.txt"), "mine");
        Find("すべて最新です");
        Check(Directory.GetFiles(Profile.RecoveryDirectory, "note.txt", SearchOption.AllDirectories)
            .Any(file => File.ReadAllText(file) == "changed elsewhere"), "Changed copy was not preserved");
    }

    static void ManyChanges()
    {
        for (var i = 0; i < 60; i++) File.WriteAllText(Combine(Source, $"many{i}.txt"), "one");
        for (var i = 0; i < 60; i++) Expect(Combine(Copy, $"many{i}.txt"), "one");
        for (var i = 0; i < 60; i++) File.WriteAllText(Combine(Source, $"many{i}.txt"), "two");
        Find("変更を確認");
        Check(File.ReadAllText(Combine(Copy, "many0.txt")) == "one", "Copied before the review");
        Click("変更を確認");
        Find("このままコピーする");
        Shot("many-changes");
        Click("このままコピーする");
        for (var i = 0; i < 60; i++) Expect(Combine(Copy, $"many{i}.txt"), "two");
        Find("すべて最新です");
    }

    static void TwoDestinations(string layout)
    {
        var other = Combine(Work, "other");
        Menu("コピー先を追加");
        Fill("DestinationPath", other);
        Click("この内容で始める");
        Find("すべて最新です");
        string[] destinations = [Copy, other];
        foreach (var destination in destinations) FindText(destination, text => Names(text, destination));
        Shot("two-destinations");
        for (var i = 0; i < destinations.Length; i++)
            foreach (var page in new[] { "履歴", "スナップショット", "ファイルを戻す" })
            {
                // The last layout keeps several folders closed.
                if (layout == "C") Expand(i);
                Menu(page, folder: layout == "C" ? 0 : i);
                Find(page == "ファイルを戻す" ? "復元を終える" : "戻る");
                FindText($"{page} of {destinations[i]}", text => Names(text, destinations[i]));
                Check(!Shown(text => Names(text, destinations[1 - i])), "Heading names the wrong destination");
                if (i == 1) Shot("heading-" + (page == "履歴" ? "history" : page == "スナップショット" ? "snapshots" : "restore"));
                if (page != "ファイルを戻す") { Click("戻る"); continue; }
                Click("復元を終える");
                Click("再開する");
                Find("すべて最新です");
            }
    }

    // A long path loses its middle on screen, but never the folder's own name.
    static bool Names(string text, string path) => text == path || text.Split('…') is [var start, var end]
        && path.StartsWith(start) && path.EndsWith(end) && end.EndsWith("\\" + GetFileName(path));

    static bool Shown(Func<string, bool> match) => AutomationElement.FromHandle(window)
        .FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().Any(e => match(e.Current.Name));

    static void Expand(int index)
    {
        var expanders = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ClassNameProperty, "Microsoft.UI.Xaml.Controls.Expander"),
            new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true)));
        Check(expanders.Count > index, $"Only {expanders.Count} folders found");
        ((ExpandCollapsePattern)expanders[index].GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        Thread.Sleep(600);
    }
}
