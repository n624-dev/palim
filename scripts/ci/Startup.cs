using System.Runtime.InteropServices;

partial class Smoke
{
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(nint process);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(nint process);

    // The app has to wait for a command that already works on the folders, and go on afterwards.
    static void Startup()
    {
        Directory.CreateDirectory(Source);
        using (var large = File.Create(Combine(Source, "large.bin"))) large.SetLength(600L << 20);
        Seed();

        using (var verify = StartCli("verify", id))
        {
            FreezeWorking(verify);
            WaitsInBackground();
            Run(Combine(App, "Palim.exe"), "--exit"); // The installer must be able to close it even now.
            Check(resident!.WaitForExit(15000) && resident.ExitCode == 0, "Waiting app did not close");
            Stop();
            WaitsInBackground();
            var output = verify.StandardOutput.ReadToEndAsync();
            NtResumeProcess(verify.Handle);
            Check(verify.WaitForExit(120000) && verify.ExitCode == 0, "Verification failed");
            Check(JsonSerializer.Deserialize<JsonElement>(output.Result).GetProperty("Problems").GetArrayLength() == 0, "Verification found problems");
        }
        Copies("note.txt", "after verification");
        Wait("resident ready", () => Health() == "UpToDate");
        CloseApp();
        Log("Started while verifying");

        new FolderCatalog(Data).McpPermission = McpPermission.Write;
        using var server = StartMcp();
        try
        {
            McpReply(McpSend(server, "initialize", new { protocolVersion = McpServer.ProtocolVersion }));
            JsonElement Call(string name) => McpReply(McpSend(server, "tools/call", new { name, arguments = new { folder = id } }));
            Launch();
            Check(!Call("status").GetProperty("isError").GetBoolean(), "MCP cannot reach the app");
            CloseApp();
            Log("Started while an MCP server waits");

            var pending = McpSend(server, "tools/call", new { name = "verify", arguments = new { folder = id } });
            FreezeWorking(server);
            WaitsInBackground(visible: true);
            NtResumeProcess(server.Handle);
            Check(!McpReply(pending).GetProperty("isError").GetBoolean(), "MCP verification failed");
            Copies("note.txt", "after tool");
            Wait("resident ready", () => Health() == "UpToDate");
            Check(!Call("backup").GetProperty("isError").GetBoolean(), "MCP cannot reach the app afterwards");
            Log("Started while an MCP tool runs");
            server.StandardInput.Close();
            Check(server.WaitForExit(10000) && server.ExitCode == 0, "MCP shutdown");
        }
        finally { if (!server.HasExited) server.Kill(true); }
    }

    static Process StartCli(params string[] args)
    {
        var info = new ProcessStartInfo(Combine(App, "palim-cli.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.ArgumentList.Add("--json");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    /// <summary>Suspends the process once it holds the command lock, however fast the runner is.</summary>
    static void FreezeWorking(Process process)
    {
        for (var attempt = 0; attempt < 2000; attempt++)
        {
            Check(!process.HasExited && NtSuspendProcess(process.Handle) == 0, "The command ended too early");
            try { using var free = new FileStream(Combine(Data, "commands.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return; }
            NtResumeProcess(process.Handle);
            Thread.Sleep(10);
        }
        throw new TimeoutException("The command never started working");
    }

    static void WaitsInBackground(bool visible = false)
    {
        resident = Start(Combine(App, "Palim.exe"), visible ? [] : ["--background"]);
        for (var i = 0; i < 24; i++) { Thread.Sleep(250); Alive(); }
    }
}
