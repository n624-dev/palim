using System.Windows.Automation;
using Microsoft.Win32;
using static Palim.Core.L;

partial class Smoke
{
    static nint window;
    static void Ui(string layout, string theme) => WithTheme(theme, () =>
    {
        Seed();
        JsonFiles.Write(Combine(Data, "ui.json"), new { Layout = layout });
        Launch(true);
        Activate();
        Find("すべて一時停止");
        Find("#HomeViewsMenu");
        if (layout == "A") Find("＋ フォルダーを追加");
        if (layout == "B") Find(null, ControlType.ListItem);
        if (layout == "C") Find("状態");
        Shot("home");

        foreach (var link in new[] { "設定", "記録" })
        {
            Click(link);
            Find("戻る");
            Find(null, link == "設定" ? ControlType.ComboBox : ControlType.Edit);
            Shot(link == "設定" ? "settings" : "records");
            Click("戻る");
        }
        Menu("履歴", "folder-menu");
        SelectFirst();
        Shot("history");
        Click("#HistoryViewMenu");
        Find("現在と比較");
        Shot("history-menu");
        Click("現在と比較");
        Find("メモ帳で2つとも開く");
        Shot("compare");
        Click("戻る");
        Find("#HistoryViewMenu");
        SelectFirst();
        Click("変更前に戻す");
        Find("退避して戻す");
        Shot("history-review");
        Click("やめる");
        Click("戻る");

        Menu("整合性を確認");
        Find("問題はありません");
        Shot("verified");
        Click("#CloseButton");
        Menu("一覧から外す");
        Find("外す");
        Shot("remove-confirm");
        Click("やめる");
        Menu("コピーするファイルを変更");
        Find("この内容で保存");
        Shot("edit");
        Click("戻る");
        File.Delete(Combine(Source, "keep.txt"));
        Menu("ファイルを戻す");
        Find("復元を終える");
        Shot("restore");
        Click("#RestoreViewMenu");
        Find("表示中をすべて選ぶ");
        Shot("restore-menu");
        Click("表示中をすべて選ぶ");
        Click("チェックしたファイルを確認");
        Find("退避して戻す");
        Shot("restore-review");
        Click("退避して戻す");
        Find("#CloseButton");
        Expect(Combine(Source, "keep.txt"), "keep");
        Shot("restored");
        Click("#CloseButton");
        Click("復元を終える");
        Find("再開する");
        Shot("resume");
        Click("再開する");

        Menu("スナップショット");
        Find("今の状態を保存");
        Shot("snapshots");
        Click("今の状態を保存");
        SelectFirst();
        Find("戻す");
        Shot("saved");
        Click("#SnapshotViewMenu");
        Find("削除する");
        Shot("snapshot-menu");
        Click("削除する");
        Find("やめる");
        Shot("delete-confirm");
        Click("やめる");
        File.WriteAllText(Combine(Source, "note.txt"), "different");
        Expect(Combine(Copy, "note.txt"), "different");
        Click("戻す");
        Find("次へ");
        Shot("snapshot-files");
        Click("次へ");
        Find("退避して戻す");
        Shot("snapshot-review");
        Click("退避して戻す");
        Find("再開する");
        Expect(Combine(Source, "note.txt"), "after");
        Click("再開する");
        Expect(Combine(Copy, "note.txt"), "after");

        using (File.Open(Combine(Source, "busy.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            // A file in use waits quietly: the home stays green and says how many wait.
            Find(string.Format(T("使用中の{0}件は閉じたあとコピーします"), 1));
            Find("すべて最新です");
            Shot("waiting");
            Menu("保留を見る");
            Find("#CloseButton");
            Shot("pending");
            Click("#CloseButton");
        }
        Expect(Combine(Copy, "busy.txt"), "");
        Menu("コピー先を追加");
        var other = Combine(Work, "other");
        Fill("DestinationPath", other);
        Find("この内容で始める");
        Shot("destination");
        Click("この内容で始める");
        Find("すべて一時停止");
        Expect(Combine(other, "note.txt"), "after");
        File.WriteAllText(Combine(Source, "both.txt"), "both");
        Expect(Combine(other, "both.txt"), "both");
        Expect(Combine(Copy, "both.txt"), "both");
        Shot("two-destinations");
        Alive();
        CloseApp();
        TakeOver(other);
    });

    static void SetTheme(bool light)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        key.SetValue("AppsUseLightTheme", light ? 1 : 0);
        NotifyThemeChange();
    }

    static void WithTheme(string theme, Action test)
    {
        SetProcessDpiAwarenessContext(-4);
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        const string preference = "AppsUseLightTheme";
        var previous = key.GetValue(preference);
        try
        {
            SetTheme(theme == "light");
            test();
        }
        catch
        {
            // Before the colors change back.
            try { CaptureScreen("failure"); }
            catch (Exception) { Log("Failure screenshot unavailable"); }
            throw;
        }
        finally
        {
            if (previous == null) key.DeleteValue(preference, false);
            else key.SetValue(preference, previous);
            NotifyThemeChange();
        }
    }

    static void TakeOver(string destination)
    {
        var marker = Combine(destination, PathSafety.MarkerName);
        var owner = File.ReadAllText(marker);
        var target = Directory.CreateDirectory(Combine(Work, "target")).FullName;
        var conflict = Combine(target, "note.txt");
        File.WriteAllText(conflict, "local");
        Environment.SetEnvironmentVariable("PALIM_DATA", Combine(Work, "second"));
        resident = Start(Combine(App, "Palim.exe"));
        Activate();
        Find("＋ フォルダーを追加");
        Shot("welcome");
        Click("＋ フォルダーを追加");
        Fill("SourcePath", target);
        Fill("DestinationPath", destination);
        Find("バックアップを引き継ぐ");
        Shot("takeover");
        Click("バックアップを引き継ぐ");
        Find("#CloseButton");
        Shot("conflicts");
        Click("#CloseButton");
        Find("戻す");
        Shot("missing-only");
        Click("戻す");
        Expect(Combine(target, "keep.txt"), "keep");
        Expect(Combine(target, "both.txt"), "both");
        Expect(conflict, "local");
        Expect(Combine(destination, "note.txt"), "after");
        Check(File.ReadAllText(marker) == owner, "Unexpected ownership change");
        Find("バックアップを引き継ぐ");
        File.Delete(conflict);
        Click("バックアップを引き継ぐ");
        Find("引き継ぐ");
        Shot("confirm-takeover");
        Click("引き継ぐ");
        Find("すべて一時停止");
        Expect(conflict, "after");
        var profile = new FolderCatalog(Data).Folders.Single();
        Check(File.ReadAllText(marker) != owner && JsonFiles.Read<BackupOwner>(marker).ProfileId == profile.Id,
            "Ownership did not transfer");
        File.WriteAllText(Combine(target, "next.txt"), "next");
        Expect(Combine(destination, "next.txt"), "next");
        Shot("adopted");
    }

    static void Activate()
    {
        Wait("main window", () =>
        {
            resident!.Refresh();
            window = resident.MainWindowHandle;
            return window != 0;
        });
        ShowWindow(window, 3);
        SetForegroundWindow(window);
        Uncover();
    }

    // A new runner can still show the first questions of Windows, the Start menu and other offers over everything.
    static void Uncover()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        var clear = DateTime.UtcNow; // More can follow a while after the first one.
        for (var until = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < until; Thread.Sleep(500))
        {
            var front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out var pid);
            if (pid == resident!.Id && DateTime.UtcNow >= clear) return;
            if (pid == resident.Id) continue;
            var name = Process.GetProcesses().FirstOrDefault(p => p.Id == pid)?.ProcessName; // It may have ended already.
            Log("Covered by " + name);
            if (name is "WWAHost" or "UserOOBEBroker")
            {
                foreach (var setup in Process.GetProcessesByName("WWAHost").Concat(Process.GetProcessesByName("UserOOBEBroker")))
                    try { setup.Kill(); } catch (Exception error) { Log(error.Message); }
                clear = DateTime.UtcNow.AddSeconds(20);
            }
            else if (name is "SearchHost" or "StartMenuExperienceHost") System.Windows.Forms.SendKeys.SendWait("{ESC}");
            else if (name is "WindowsTerminal") ShowWindow(front, 6);
            SetForegroundWindow(window);
        }
    }

    static AutomationElement Find(string? key, ControlType? type = null, int index = 0)
    {
        Condition match = key == null ? Condition.TrueCondition
            : key.StartsWith('#') ? new PropertyCondition(AutomationElement.AutomationIdProperty, key[1..])
            : new PropertyCondition(AutomationElement.NameProperty, T(key));
        if (type != null) match = new AndCondition(match, new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        var enabled = new AndCondition(match, new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        AutomationElement? found = null;
        var process = new PropertyCondition(AutomationElement.ProcessIdProperty, resident!.Id);
        Wait("Missing control " + (key ?? type!.ProgrammaticName), () =>
        {
            var skip = index;
            try
            {
                // Flyouts can live under a separate top-level window.
                foreach (AutomationElement root in AutomationElement.RootElement.FindAll(TreeScope.Children, process))
                {
                    foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, enabled))
                    {
                        if (IsCaptionButton(element) || skip-- > 0) continue;
                        found = element;
                        return true;
                    }
                }
            }
            catch (ElementNotAvailableException) { }
            return false;
        }, 25);
        return found!;
    }

    /// <summary>Text that contains a value, such as a file name or a path.</summary>
    static void FindText(string description, Func<string, bool> match) => Wait("Missing text " + description, () =>
    {
        try
        {
            var process = new PropertyCondition(AutomationElement.ProcessIdProperty, resident!.Id);
            return AutomationElement.RootElement.FindAll(TreeScope.Children, process).Cast<AutomationElement>()
                .SelectMany(root => root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>())
                .Any(element => match(element.Current.Name));
        }
        catch (ElementNotAvailableException) { return false; }
    }, 25);

    // The window's own Close and Restore buttons share names with app buttons in English.
    static bool IsCaptionButton(AutomationElement element) =>
        element.Current.ControlType == ControlType.Button && window != 0
        && element.Current.BoundingRectangle.Top < AutomationElement.FromHandle(window).Current.BoundingRectangle.Top + 24;

    static void Click(string key, ControlType? type = null, int index = 0)
    {
        Log("Click " + key);
        for (var attempt = 1; ; attempt++)
        {
            var element = Find(key, type, index);
            try
            {
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
                else if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand)) ((ExpandCollapsePattern)expand).Expand();
                else ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                break;
            }
            // A menu can replace its items while it opens. Look the control up again.
            catch (ElementNotAvailableException) when (attempt < 3) { Thread.Sleep(450); }
        }
        Thread.Sleep(450);
    }

    static void SelectFirst() =>
        ((SelectionItemPattern)Find(null, ControlType.ListItem).GetCurrentPattern(SelectionItemPattern.Pattern)).Select();

    static void Fill(string field, string value) =>
        ((ValuePattern)Find("#" + field).GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);

    static void Menu(string command, string? screenshot = null, int folder = 0)
    {
        Click("#HomeViewsMenu", index: folder);
        Find(command, ControlType.MenuItem);
        if (screenshot != null) Shot(screenshot);
        Click(command, ControlType.MenuItem);
    }

    static void Shot(string name)
    {
        Thread.Sleep(350);
        Alive();
        Uncover();
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        Check(pid == resident!.Id, "Palim not in foreground, but " + Process.GetProcessById(pid).ProcessName);
        Capture(window, name);
    }
}
