using System.Runtime.InteropServices;

namespace Palim.App;

/// <summary>Notification area icon. WinUI has none of its own, so this calls the shell directly.</summary>
internal sealed class Tray : IDisposable
{
    private const uint Callback = 0x8001, AddIcon = 0, ModifyIcon = 1, DeleteIcon = 2;
    private readonly IntPtr window;
    private readonly string folder;
    private readonly Dictionary<string, IntPtr> icons = [];
    private IntPtr icon;
    private readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly SubclassProcedure procedure; // Kept alive while the window can call it.
    private string tip = "Palim";

    public event Action? Open;
    public event Action? SessionEnding;
    /// <summary>Menu entries, read each time the menu opens.</summary>
    public Func<IReadOnlyList<(string Text, Action Run)>> Menu { get; set; } = () => [];

    public Tray(IntPtr window, string folder)
    {
        this.window = window;
        this.folder = folder;
        icon = Load("app.ico");
        procedure = Handle;
        SetWindowSubclass(window, procedure, 1, 0);
        Send(AddIcon);
    }

    /// <summary>Shows one of the .ico files next to the app (the state is drawn into it) with its tooltip.</summary>
    public void SetState(string file, string text)
    {
        var next = Load(file);
        if (next == IntPtr.Zero) next = icon;
        if (next == icon && text == tip) return;
        (icon, tip) = (next, text);
        Send(ModifyIcon);
    }

    private IntPtr Load(string file)
    {
        if (!icons.TryGetValue(file, out var loaded))
            icons[file] = loaded = LoadImageW(IntPtr.Zero, Path.Combine(folder, file), 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x10);
        return loaded;
    }

    public void Notify(string message) => Send(ModifyIcon, message);

    private void Send(uint operation, string? balloon = null)
    {
        var data = new IconData
        {
            Size = (uint)Marshal.SizeOf<IconData>(), Window = window, Id = 1,
            Flags = 0x1 | 0x2 | 0x4 | 0x80 | (balloon == null ? 0u : 0x10u), // message, icon, tip, show tip, info
            CallbackMessage = Callback, Icon = icon, Tip = tip.Length > 127 ? tip[..127] : tip,
            Info = balloon ?? "", InfoTitle = balloon == null ? "" : "Palim", InfoFlags = 1
        };
        Shell_NotifyIconW(operation, ref data);
    }

    private IntPtr Handle(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint reference)
    {
        if (message == Callback)
        {
            var mouse = (uint)lParam & 0xFFFF;
            if (mouse is 0x202 or 0x203 or 0x405) Open?.Invoke(); // click, double click, balloon click
            else if (mouse is 0x205) ShowMenu();
            return IntPtr.Zero;
        }
        if (message == taskbarCreated) Send(AddIcon); // Explorer restarted.
        if (message == 0x16 && wParam != IntPtr.Zero) SessionEnding?.Invoke(); // WM_ENDSESSION
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        var entries = Menu();
        var menu = CreatePopupMenu();
        for (var i = 0; i < entries.Count; i++) AppendMenuW(menu, 0, (nuint)(i + 1), entries[i].Text);
        GetCursorPos(out var point);
        SetForegroundWindow(window); // Otherwise the menu stays open when clicking elsewhere.
        var chosen = TrackPopupMenu(menu, 0x100 | 0x2, point.X, point.Y, 0, window, IntPtr.Zero);
        DestroyMenu(menu);
        if (chosen > 0 && chosen <= entries.Count) entries[chosen - 1].Run();
    }

    public void Dispose()
    {
        Send(DeleteIcon);
        RemoveWindowSubclass(window, procedure, 1);
        foreach (var loaded in icons.Values)
            if (loaded != IntPtr.Zero) DestroyIcon(loaded);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    private delegate IntPtr SubclassProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint reference);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint operation, ref IconData data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr window, SubclassProcedure procedure, nuint id, nuint reference);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
