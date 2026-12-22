using System.Text;

partial class Smoke
{
    static void Mcp(McpPermission permission)
    {
        Seed(permission);
        Launch();
        var version = VersionPath();
        var utf8 = new UTF8Encoding(false);
        using var server = Process.Start(new ProcessStartInfo(Combine(App, "palim-cli.exe"), "mcp")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8
        })!;
        int serial = 0;
        JsonElement Rpc(string method, object parameters)
        {
            server.StandardInput.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++serial, method, @params = parameters }));
            var line = server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
            var reply = JsonSerializer.Deserialize<JsonElement>(line!);
            Check(reply.GetProperty("jsonrpc").GetString() == "2.0" && reply.GetProperty("id").GetInt32() == serial, method);
            return reply.GetProperty("result");
        }
        try
        {
            Rpc("initialize", new { protocolVersion = "2025-11-25" }).GetProperty("capabilities").GetProperty("tools");
            server.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            string[] tools = ["status", "history", "read", "diff", "backup", "pause", "resume", "verify", "restore"];
            var count = permission switch { McpPermission.ReadOnly => 4, McpPermission.Write => 8, _ => 9 };
            var listed = Rpc("tools/list", new { }).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString());
            Check(listed.Order().SequenceEqual(tools.Take(count).Order()), "Wrong advertised permissions");
            foreach (var name in tools)
            {
                var arguments = new System.Collections.Generic.Dictionary<string, object> { ["folder"] = id };
                if (name is "read" or "diff" or "restore") arguments["version"] = version;
                if (name == "restore") arguments["yes"] = true;
                var result = Rpc("tools/call", new { name, arguments });
                var denied = !tools.Take(count).Contains(name);
                var text = result.GetProperty("content")[0].GetProperty("text").GetString();
                Check(result.GetProperty("isError").GetBoolean() == denied && (!denied || text == "This tool is not allowed."), name);
                Log(name + (denied ? " denied" : " allowed"));
            }
            Expect(Combine(Source, "note.txt"), permission == McpPermission.Execute ? "before" : "after");
            server.StandardInput.Close();
            Check(server.WaitForExit(10000) && server.ExitCode == 0, "MCP shutdown");
        }
        finally { if (!server.HasExited) server.Kill(true); }
    }
}
