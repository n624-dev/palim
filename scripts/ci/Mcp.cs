using System.Text;
using System.Threading.Tasks;

partial class Smoke
{
    static int serial;

    static Process StartMcp()
    {
        var utf8 = new UTF8Encoding(false);
        return Process.Start(new ProcessStartInfo(Combine(App, "palim-cli.exe"), "mcp")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8
        })!;
    }

    static Task<string?> McpSend(Process server, string method, object parameters)
    {
        server.StandardInput.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++serial, method, @params = parameters }));
        return server.StandardOutput.ReadLineAsync();
    }

    static JsonElement McpReply(Task<string?> pending)
    {
        var reply = JsonSerializer.Deserialize<JsonElement>(pending.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult()!);
        Check(reply.GetProperty("jsonrpc").GetString() == "2.0" && reply.GetProperty("id").GetInt32() == serial, "Wrong MCP reply");
        return reply.GetProperty("result");
    }

    static void Mcp(McpPermission permission)
    {
        Seed(permission);
        Launch();
        var version = VersionPath();
        using var server = StartMcp();
        JsonElement Rpc(string method, object parameters) => McpReply(McpSend(server, method, parameters));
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
