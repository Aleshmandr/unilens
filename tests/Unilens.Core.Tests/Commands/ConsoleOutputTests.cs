using System.Text;
using Unilens.Commands;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Commands;

/// <summary>The encoding of what the commands print to a file or a pipe.</summary>
public sealed class ConsoleOutputTests
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public void TheRedirectedWriterWritesUtf8WithoutAByteOrderMark()
    {
        using MemoryStream stream = new();
        TextWriter writer = ConsoleOutput.CreateWriter(stream);

        writer.Write("Проект");

        Assert.Equal(Encoding.UTF8.GetBytes("Проект"), stream.ToArray());
    }

    [Fact]
    public async Task RedirectedOutputIsUtf8()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only on Windows does the console output use another code page than UTF-8.");
        }

        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Проект");

        UnilensRun run = await UnilensExecutable.RunAsync(["stop", "--project", root], temp.Folder("home"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"No daemon runs for {DaemonIdentity.Create(root).ProjectRoot}.{Environment.NewLine}", StrictUtf8.GetString(run.Output));
        Assert.Empty(run.Error);
    }

    [Fact]
    public async Task RedirectedErrorsAreUtf8()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only on Windows does the console output use another code page than UTF-8.");
        }

        using TempFolder temp = TempFolder.Create();
        string folder = temp.Folder("Папка");
        temp.UnityProject(Path.Combine("Папка", "Игра"));
        temp.UnityProject(Path.Combine("Папка", "Проект"));

        UnilensRun run = await UnilensExecutable.RunAsync(["stop", "--project", folder], temp.Folder("home"));

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Output);
        string error = StrictUtf8.GetString(run.Error);
        Assert.StartsWith("unilens: ", error, StringComparison.Ordinal);
        Assert.Contains("Папка is not inside a Unity project; Unity projects below it: ", error, StringComparison.Ordinal);
        Assert.Contains(Path.Combine("Папка", "Игра"), error, StringComparison.Ordinal);
        Assert.Contains(Path.Combine("Папка", "Проект"), error, StringComparison.Ordinal);
    }
}
