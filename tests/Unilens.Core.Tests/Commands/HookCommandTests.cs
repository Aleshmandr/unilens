using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Unilens.Commands;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Commands;

/// <summary>How <c>unilens hook claude-post-tool-use</c> reads what Claude Code sends.</summary>
public sealed class HookCommandTests
{
    // Claude Code writes non-ASCII letters as raw UTF-8, not as \u escapes.
    private static readonly JsonSerializerOptions RawUtf8 = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task ReadsTheInputAsUtf8()
    {
        string json = ToolInput(Path.Combine("Проект", "Assets", "Скрипт.cs"));
        using MemoryStream stdin = new(Encoding.UTF8.GetBytes(json));

        Assert.Equal(json, await HookCommand.ReadInputAsync(stdin, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FindsTheProjectOfAnEditedFileWhosePathHasNonAsciiLetters()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only on Windows does the console input use another code page than UTF-8.");
        }

        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Проект");
        string script = Path.Combine(root, "Assets", "Скрипт.cs");
        File.WriteAllText(script, "class Script { }\n");
        string home = temp.Folder("home");

        // A daemon for the project as the instance file names it: the hook connects only when it found that project.
        DaemonIdentity identity = DaemonIdentity.Create(root);
        string socketPath = Path.Combine(temp.RootPath, "d.sock");
        using Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen();
        new InstanceInfo(Environment.ProcessId, identity.ProjectRoot, BuildInfo.Version, socketPath, DateTimeOffset.UtcNow)
            .Write(new InstancePaths(home, temp.Folder("sockets")).InstanceFile(identity.Id));

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using Process hook = UnilensExecutable.Start(["hook", "claude-post-tool-use"], home);
        Task<UnilensRun> run = UnilensExecutable.FinishAsync(hook, Encoding.UTF8.GetBytes(ToolInput(script)), timeout.Token);
        Task<Socket> accept = listener.AcceptAsync(timeout.Token).AsTask();

        Assert.Same(accept, await Task.WhenAny(accept, run));

        // No MCP answer: the hook gives up silently, as with a daemon that fails.
        (await accept).Dispose();
        UnilensRun result = await run;
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Output);
    }

    private static string ToolInput(string filePath) => JsonSerializer.Serialize(
        new Dictionary<string, object>
        {
            ["hook_event_name"] = "PostToolUse",
            ["tool_name"] = "Edit",
            ["tool_input"] = new Dictionary<string, string> { ["file_path"] = filePath },
        },
        RawUtf8);
}
