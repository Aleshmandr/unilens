#:property PublishAot=false
// Run from the repository root after packaging: dotnet run --file scripts/test-codex.cs -- <native-rid>
// Exercise the commands that Codex actually reads. No Codex account or external release is needed.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 1)
{
    throw new ArgumentException("Expected the runtime identifier of a local release archive.");
}

bool windows = OperatingSystem.IsWindows();
string name = windows ? "unilens-windows" : "unilens";
JsonElement market = ReadJson(".agents/plugins/marketplace.json");
JsonElement entry = market.GetProperty("plugins").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);
string source = entry.GetProperty("source").GetProperty("path").GetString()!;
JsonElement manifest = ReadJson(Path.Combine(source, ".codex-plugin/plugin.json"));
string version = manifest.GetProperty("version").GetString()!;
Check(manifest.GetProperty("name").GetString() == name, "Wrong Codex manifest");
string build = $"unilens-{version}-{args[0]}";
string archive = build + (windows ? ".zip" : ".tar.gz");
string work = Directory.CreateTempSubdirectory("ulc-").FullName;
string home = Path.Combine(work, "Codex home");
string marketplace = market.GetProperty("name").GetString()!;
string installed = Path.Combine(home, "plugins/cache", marketplace, name, version);
string cache = Path.Combine(home, "plugins/data", name + "-" + marketplace, "builds", build);
string binary = Path.Combine(cache, windows ? "unilens.exe" : "unilens");
string project = Path.Combine(work, "Unity project");
string release = Path.Combine(work, "release");
string[] files = ["Assets/Shared/Linked.cs", "Assets/Scripts/Battle/BattleConfig.cs"];
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
CancellationToken token = timeout.Token;

try
{
    CopyFolder(source, installed);
    CopyFolder("tests/Unilens.Core.Tests/Fixtures/NavigationProject", project);
    Check(File.Exists(Path.Combine(installed, manifest.GetProperty("skills").GetString()!, "unilens/SKILL.md")), "Missing skill");
    JsonElement mcp = ReadJson(Path.Combine(installed, manifest.GetProperty("mcpServers").GetString()!))
        .GetProperty("mcpServers").GetProperty("unilens");
    JsonElement hook = ReadJson(Path.Combine(installed, manifest.GetProperty("hooks").GetString()!))
        .GetProperty("hooks").GetProperty("PostToolUse")[0];
    Check(Regex.IsMatch("apply_patch", hook.GetProperty("matcher").GetString()!), "Wrong hook matcher");
    string command = hook.GetProperty("hooks")[0].GetProperty("command").GetString()!;
    string dir = Directory.CreateDirectory(Path.Combine(release, "v" + version)).FullName;
    string copy = Path.Combine(dir, archive);
    File.Copy(Path.Combine("dist", archive), copy);
    using FileStream stream = File.OpenRead(copy);
    string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    stream.Close();
    File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), hash + "  " + archive + "\n");

    // The fixture omits Unity's reference assemblies. Empty scripts isolate these diagnostics.
    ClearEdits();
    Check(await HookAsync(command, cold: true) == "" && !File.Exists(binary), "Cold hook must be silent and offline");
    await ConnectAsync(mcp);
    Check(File.ReadAllText(Path.Combine(cache, ".unilens-download")).Contains("sha256=" + hash), "Wrong installed archive");
    Directory.Move(release, release + "-offline");
    await ConnectAsync(mcp);
    for (int i = 0; i < files.Length; i++)
    {
        File.WriteAllText(Path.Combine(project, files[i]), $"#error UNILENS_TEST_{i}\n");
    }

    string output = await HookAsync(command);
    Check(output.Contains("UNILENS_TEST_0") && output.Contains("UNILENS_TEST_1"), "Missing patch diagnostics: " + output);
    JsonElement result = JsonSerializer.Deserialize<JsonElement>(output).GetProperty("hookSpecificOutput");
    Check(result.GetProperty("hookEventName").GetString() == "PostToolUse", "Unexpected hook event");
    ClearEdits();
    Check(await HookAsync(command) == "", "Clean edit must be silent");
    Console.WriteLine($"Passed {name}@{marketplace} {version} on {args[0]}: install, offline restart, two edits and fixes.");
}
finally
{
    if (File.Exists(binary))
    {
        ProcessStartInfo stop = StartInfo(binary);
        stop.ArgumentList.Add("stop");
        stop.ArgumentList.Add("--all");
        using Process child = Process.Start(stop)!;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        await child.WaitForExitAsync(deadline.Token);
    }

    for (int retry = 0; ; retry++)
    {
        try
        {
            Directory.Delete(work, recursive: true);
            break;
        }
        catch (IOException) when (windows && retry < 20)
        {
            await Task.Delay(250);
        }
    }
}

void ClearEdits()
{
    foreach (string file in files)
    {
        File.WriteAllText(Path.Combine(project, file), "// clean\n");
    }
}

ProcessStartInfo StartInfo(string executable)
{
    ProcessStartInfo start = new(executable)
    {
        WorkingDirectory = project, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
    };
    foreach (string key in new[] { "UNILENS_BIN", "UNILENS_DOWNLOAD", "UNILENS_RID", "UNILENS_USE_RELEASE" })
    {
        start.Environment.Remove(key);
    }

    start.Environment["HOME"] = start.Environment["USERPROFILE"] = work;
    start.Environment["CODEX_HOME"] = home;
    start.Environment["UNILENS_HOME"] = Path.Combine(work, "state");
    start.Environment["UNILENS_RELEASE_URL"] = new Uri(release).AbsoluteUri;
    return start;
}

async Task<string> HookAsync(string command, bool cold = false)
{
    ProcessStartInfo start = StartInfo(windows ? "cmd.exe" : "/bin/sh");
    if (windows)
    {
        start.Arguments = "/d /s /c \"" + command + "\"";
    }
    else
    {
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
    }

    start.Environment["PLUGIN_ROOT"] = installed;
    start.Environment["CLAUDE_PLUGIN_DATA"] = Path.Combine(work, "unused");
    string patch = "*** Begin Patch\n" + string.Concat(files.Select(f => $"*** Update File: {f}\n")) + "*** End Patch";
    byte[] input = JsonSerializer.SerializeToUtf8Bytes(new
    {
        hook_event_name = "PostToolUse", tool_name = "apply_patch", cwd = project, tool_input = new { command = patch },
        tool_response = "Exit code: 0\n",
    });
    using Process process = Process.Start(start)!;
    using CancellationTokenRegistration kill = token.Register(() => process.Kill(entireProcessTree: true));
    try
    {
        await process.StandardInput.BaseStream.WriteAsync(input, token);
    }
    catch (IOException) when (cold)
    {
        // With no installed build the launcher exits before reading stdin. Codex accepts a closed pipe here.
        // Still check the exit code, output and absence of a download.
    }

    process.StandardInput.Close();
    string output = await process.StandardOutput.ReadToEndAsync(token);
    await process.WaitForExitAsync(token);
    Check(process.ExitCode == 0, "Hook failed");
    return output;
}

async Task ConnectAsync(JsonElement mcp)
{
    ProcessStartInfo start = StartInfo(mcp.GetProperty("command").GetString()!);
    foreach (JsonElement argument in mcp.GetProperty("args").EnumerateArray())
    {
        start.ArgumentList.Add(argument.GetString()!);
    }
    foreach (JsonProperty property in mcp.GetProperty("env").EnumerateObject())
    {
        start.Environment[property.Name] = property.Value.GetString();
    }

    using Process process = Process.Start(start)!;
    using CancellationTokenRegistration kill = token.Register(() => process.Kill(entireProcessTree: true));
    try
    {
        await RequestAsync(1, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test-codex", version = "1" } });
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), token);
        JsonElement list = await RequestAsync(2, "tools/list", new { });
        Check(list.GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").GetString() == "get_diagnostics"), "Missing diagnostics tool");
        JsonElement symbol = await RequestAsync(3, "tools/call", new { name = "find_symbol", arguments = new { query = "BattleLoop" } });
        Check(symbol.ToString().Contains("Nav.Battle.BattleLoop"), "Wrong project: " + symbol);
    }
    finally
    {
        process.StandardInput.Close();
        await process.WaitForExitAsync(token);
    }

    async Task<JsonElement> RequestAsync(int id, string method, object parameters)
    {
        string line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        await process.StandardInput.WriteLineAsync(line.AsMemory(), token);
        while (await process.StandardOutput.ReadLineAsync(token) is { } reply)
        {
            JsonElement message = JsonSerializer.Deserialize<JsonElement>(reply);
            if (message.TryGetProperty("id", out JsonElement responseId) && responseId.GetInt32() == id)
            {
                Check(!message.TryGetProperty("error", out _), reply);
                return message.GetProperty("result");
            }
        }
        throw new IOException("MCP closed before replying to " + method);
    }
}

static void CopyFolder(string from, string to)
{
    foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
        string target = Path.Combine(to, Path.GetRelativePath(from, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target);
    }
}

static JsonElement ReadJson(string path) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path));

static void Check(bool success, string message)
{
    if (!success)
    {
        throw new InvalidOperationException(message);
    }
}
