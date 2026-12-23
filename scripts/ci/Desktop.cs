using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

partial class Smoke
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint FindWindowEx(nint parent, nint after, string? className, string? title);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint handle, out Rectangle rect);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint handle);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle, out int pid);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint handle, int command);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint context);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeout(nint window, uint message, nint param, string value, uint flags, uint timeout, out nuint result);

    // WM_SETTINGCHANGE to HWND_BROADCAST, with SMTO_ABORTIFHUNG.
    static void NotifyThemeChange() => SendMessageTimeout(0xffff, 0x1a, 0, "ImmersiveColorSet", 2, 500, out _);

    static void Capture(nint handle, string name)
    {
        // RECT stores right and bottom in the last two fields.
        Check(GetWindowRect(handle, out var rect), "Window bounds");
        rect = Rectangle.FromLTRB(rect.X, rect.Y, rect.Width, rect.Height);
        rect.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen);
        CaptureScreen(name, rect);
    }

    static void CaptureScreen(string name, Rectangle? area = null)
    {
        var rect = area ?? System.Windows.Forms.SystemInformation.VirtualScreen;
        using var bitmap = new Bitmap(rect.Width, rect.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Location, Point.Empty, bitmap.Size);
        bitmap.Save(Combine(Output, $"{label}-{name}.png"), ImageFormat.Png);
        Log(name);
    }

    static void Tray()
    {
        SetProcessDpiAwarenessContext(-4);
        var icons = Directory.GetFiles(App, "*.ico");
        foreach (var source in Directory.GetFiles("src/Palim.App", "*.ico"))
            Check(icons.Contains(Combine(App, GetFileName(source))), "Missing packaged icon");
        Check(icons.Length >= 5, "Missing tray icons");
        foreach (var icon in icons)
        {
            for (int size = 16; size <= 64; size++)
            {
                var handle = LoadImageW(0, icon, 1, size, size, 0x10);
                Check(handle != 0, $"{GetFileName(icon)} at {size}");
                DestroyIcon(handle);
            }
            Log(GetFileName(icon) + " 16..64");
        }

        var taskbar = FindWindowEx(0, 0, "Shell_TrayWnd", null);
        var area = taskbar == 0 ? 0 : FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        if (area == 0 || !IsWindowVisible(area))
        {
            Log("No visible taskbar notification area on runner. Skipping tray screenshots.");
            return;
        }
        void Attempt(string state)
        {
            Alive();
            try { Capture(area, state); }
            catch (Exception error) { Log($"Notification area unavailable for {state}: {error.GetType().Name}"); }
        }
        resident = Start(Combine(App, "Palim.exe"), "--background");
        Wait("empty app", () => File.Exists(Combine(Data, "commands.lock")));
        Thread.Sleep(1500);
        Attempt("empty");
        CloseApp();
        Seed();
        new FolderCatalog(Data).InUseWarning = InUseWarning.Immediately; // So the warning icon shows at once.
        Launch();
        Attempt("ready");
        Cli("pause", id);
        Check(Health() == "Paused", "Expected paused");
        Attempt("paused");
        for (int i = 0; i < 300; i++) File.WriteAllText(Combine(Source, $"item{i}.txt"), "test");
        Cli("resume", id);
        if (Health() == "Copying") Attempt("copying");
        else Log("Copying completed before capture");
        Wait("copied", () => Health() == "UpToDate", 120);
        using var held = File.Open(Combine(Source, "busy.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Cli("backup", id);
        Wait("warning", () => Health() == "NeedsAttention");
        Attempt("warning");
    }
}
