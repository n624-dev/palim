using static Palim.Core.L;

partial class Smoke
{
    // The Vim of Git for Windows keeps its .swp open for writing, and leaves it behind when killed.
    static void Editor()
    {
        var vim = Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "vim.exe");
        Check(File.Exists(vim), "Vim is missing on this runner");
        Seed();
        Launch();
        var swap = Combine(Source, ".draft.txt.swp");
        bool Waiting() => Cli("pending", id).EnumerateArray().Any(p => p.GetProperty("RelativePath").GetString() == GetFileName(swap));

        Process Edit()
        {
            var info = new ProcessStartInfo(vim)
            {
                WorkingDirectory = Source, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-u", "NONE", "-i", "NONE", "--not-a-term", "draft.txt" }) info.ArgumentList.Add(arg);
            info.Environment["TERM"] = "xterm";
            var process = Process.Start(info)!;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.StandardInput.Write("ihello from vim\u001b:preserve\r");
            process.StandardInput.Flush();
            Wait("swap file", () => File.Exists(swap));
            Wait("swap file pending", Waiting);
            return process;
        }

        using (var process = Edit())
        {
            Wait("quiet waiting", () => Health() == "UpToDate");
            Copies("other.txt", "copied meanwhile");
            using var status = Process.Start(new ProcessStartInfo(Combine(App, "palim-cli.exe"), ["status", id])
                { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
            var text = status.StandardOutput.ReadToEnd();
            Check(text.Contains(FolderSession.WaitingText(1)), "Status does not say that a file waits: " + text);
            process.Kill(true);
            process.WaitForExit();
        }
        Check(File.Exists(swap), "Vim removed its swap file");
        // No command here: the app itself has to notice that the file was released.
        Wait("left-over swap file copied", () => File.Exists(Combine(Copy, GetFileName(swap))));
        Wait("nothing pending", () => Cli("pending", id).GetArrayLength() == 0);
        Check(File.ReadAllBytes(swap).SequenceEqual(File.ReadAllBytes(Combine(Copy, GetFileName(swap)))), "Swap file copy differs");
        Log("Killed editor passed");

        File.Delete(swap);
        using (var process = Edit())
        {
            process.StandardInput.Write(":wq\r");
            process.StandardInput.Flush();
            Check(process.WaitForExit(20000), "Vim did not quit");
        }
        Check(!File.Exists(swap), "Swap file remains after quitting");
        Expect(Combine(Copy, "draft.txt"), "hello from vim\n");
        Wait("nothing pending", () => Cli("pending", id).GetArrayLength() == 0 && Health() == "UpToDate");
        Check(Cli("verify", id).GetProperty("Problems").GetArrayLength() == 0, "Integrity check failed");
    }
}
