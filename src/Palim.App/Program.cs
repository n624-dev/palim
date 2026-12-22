using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Palim.App;

internal static class Program
{
    /// <summary>PALIM_DATA points a test run at its own data, apart from the installed app.</summary>
    public static readonly string DataDirectory = Environment.GetEnvironmentVariable("PALIM_DATA") is { Length: > 0 } custom
        ? custom : DefaultDataDirectory();

    /// <summary>
    /// Versions before 1.0 kept data in "MsysOneDriveBackup". It is used where it is, not moved:
    /// the folder list holds absolute paths to each folder's state and recovery files.
    /// </summary>
    private static string DefaultDataDirectory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var current = Path.Combine(local, "Palim");
        var old = Path.Combine(local, "MsysOneDriveBackup");
        return !Directory.Exists(current) && Directory.Exists(old) ? old : current;
    }

    private static readonly string Name = @"Local\Palim" + (Environment.GetEnvironmentVariable("PALIM_DATA") is { Length: > 0 } custom
        ? "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(custom)))[..8] : "");

    [STAThread]
    private static void Main(string[] args)
    {
        // Used by the installer: ask the running instance to stop copying and quit.
        if (args is ["--exit"]) { Environment.ExitCode = ExitRunningInstance() ? 0 : 1; return; }
        using var instance = new Mutex(true, Name, out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".Show");
        if (!first) { show.Set(); return; }
        using var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".Exit");

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            var app = new App(args is [Autostart.BackgroundArgument]);
            ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Window?.BringForward(), null, Timeout.Infinite, false);
            ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => app.Window?.RequestExit(), null, Timeout.Infinite, false);
        });
        GC.KeepAlive(instance);
    }

    private static bool ExitRunningInstance()
    {
        if (!EventWaitHandle.TryOpenExisting(Name + ".Exit", out var exit)) return true;
        using (exit)
        {
            using var instance = new Mutex(false, Name);
            exit.Set();
            try
            {
                if (!instance.WaitOne(TimeSpan.FromSeconds(30))) return false;
                instance.ReleaseMutex();
            }
            catch (AbandonedMutexException) { instance.ReleaseMutex(); }
            return true;
        }
    }
}
